# Architectural constraints

These are the rules a change to Reeve must not break. Read the [architecture overview](README.md) first for the
shape they protect. Some rules are checked by the build (an MSBuild target, a startup validation, a
generated-file comparison) and the text says so. The others are conventions held at review.

## Layering and dependencies

### Dependency direction

`Reeve.Domain` references `Reeve.Contracts`, `Reeve.Api.Contracts` and no other Reeve project. `Reeve.Api.Contracts`
references `Reeve.Contracts` only, and no plugin and no SDK project (`REEVE0007`) may reference it. `Reeve.Application` references Domain, Contracts, Api.Contracts, the
plugin abstractions and the plugin packaging contract, never Infrastructure. `Reeve.Infrastructure` and `Reeve.Api` sit
outermost and may reference inward.

MSBuild targets in `backend/Directory.Build.targets` fail the build on a forbidden edge. Each constrained layer
declares the projects it may reference (`REEVE0001`) and the full `Reeve.*` assembly closure it may compile
against (`REEVE0002`). The workload and workflow engines are consumed only as packages, so a project reference
to a local copy of either is an error.

`Reeve.Egress` holds the outbound-HTTP code that the backend and the pool process must run identically: the
redirect handler (including the rule that keeps a GitLab request inside its project), the recorded-path redaction,
certificate pinning, the check of a certificate against the operator's listed roots, the record of a rejected
certificate, the cap of a request's HTTP version at HTTP/2, so no request leaves over HTTP/3
(`TcpHttpVersionHandler`), the handler that sends a request with `Connection: close` over a connection that is not reused
(`ConnectionCloseHandler`), and the helper that builds client TLS options without session resumption (`OutboundTls`).
The two lists for `Reeve.Egress` in `backend/Directory.Build.targets` allow it a project reference to
`Reeve.PluginAbstractions` only and a compile closure of the `Reeve.*` assemblies that project reaches
(`REEVE0001`, `REEVE0002`). The reference list of `Reeve.PluginHost` admits `Reeve.PluginHost.Protocol`, `Reeve.PluginHost.Grains`, `Reeve.Egress` and `Reeve.PluginPackaging`; `Reeve.Infrastructure`
has no list. `Reeve.PluginHost` admits `Reeve.PluginHost.Runtime` as well.

`Reeve.PluginHost.Runtime` holds what runs a plugin and is the same in the pool process and in the library of a native
plugin: the facades, the egress client, feeds, flows, blocks and metrics. It references `Reeve.PluginHost.Protocol` and
`Reeve.Egress` only, no Orleans and no ASP.NET Core, and it compiles ahead of time, so it uses no reflection that
trimming breaks. `Reeve.PluginHost.Native` is that library, `libreeve.so.1`, and references `Reeve.PluginHost.Runtime`
only. No project but its tests references `Reeve.PluginHost.Native`.

`Reeve.PluginHost.Grains` holds the Orleans grain interfaces and the `[GenerateSerializer]` records of a plugin pool's
cluster, and the wire records, routes and certificate validator of the pool cluster's HTTP store. The build enforces its own references: it takes no `Reeve.*` project and compiles against no `Reeve.*`
assembly (`REEVE0001`, `REEVE0002`). That only `Reeve.PluginHost` and `Reeve.Infrastructure` reference it is a rule
held at review.

The plugin SDK's reference closure contains no Orleans assembly and no `Reeve.PluginHost.Grains`, so the SDK can
compile to a native library; a test walks the references of every SDK assembly a plugin compiles against and fails on
any such name. Orleans is not in the set shared with a plugin's load context. A plugin that names an Orleans assembly
anyway gets the host's copy through the default-context fallback, and that is not a dependency of the SDK.

### Core holds no plugin knowledge

No backend project references a plugin project or package (`REEVE0003`). Plugins live in separate repositories
and reach the host only through their manifest and the pool. The factory, the workflow blocks and
the alert subscribers of a plugin are read from the `declared` section of its manifest, and the workflow engine dispatches by block-type string and references no device, room or scene type.

### The plugin reference set

A .NET plugin references only the plugin-abstractions package, the contracts package, the plugin-authoring helpers,
the shared adapter wire-protocol contracts and NuGet packages, never the application, infrastructure, domain or
API-contracts assemblies. Those are the only assemblies shared with a plugin's load context. Anything else a plugin
ships loads isolated, and a shared type whose identity splits fails with a missing-method error at first use. A native
plugin references `reeve.h` of the SDK and links `libreeve.so.1`; it never ships that library, and the install and the
pool refuse a build that does.

The plugin SDK is not in this repository. Its projects live in the SDK repository and reach the host as NuGet packages
at the one version in `ReeveSdkVersion` (`Directory.Packages.props`), and the build refuses a package downgrade
(NU1605) or an unmet package dependency (NU1608). `REEVE0004` fails the build of a backend project that references a
package whose id starts with `Reeve` or `ReeveWorkflow` and is not in the project's `ReeveAllowedPackageReference`
list in `backend/Directory.Build.targets`, so the SDK packages each layer takes are named per layer.

### Hardware-bound integrations run beside the backend

An integration that needs a radio pinned to a host or a heavy native runtime ships as its own container with a
thin companion plugin in a pool. The backend never references adapter-side native libraries, and the sidecar
never touches the database: its persistence flows through its plugin.  Do not add a sidecar for a protocol that is only a network socket.

### Runtime and language floor

The backend, mobile app, in-tree services and plugin SDK target .NET 11. Every project reads its target
framework from the root `Directory.Build.props`:

- `$(ReeveTargetFramework)` is the host runtime (backend, its tests and tools).
- `$(ReeveSdkTargetFramework)` is the plugin SDK framework for every packable library and plugin fixture. It is
  never newer than the host's.
- `$(ReeveMobileTargetFramework)` and `$(ReeveAndroidTargetFramework)` follow the MAUI workload.

The web client is React with strict TypeScript under Vite, lint allows no warnings, and `frontend/src` holds no `.js` files.

### The data stack follows the runtime's major

EF Core, Npgsql EF and the EF Core data-protection store carry the runtime's major version (11.x), which the
TimescaleDB provider is built for. The version is pinned once in `Directory.Packages.props` and moves only
together with that provider. Migrations are scaffolded with the `dotnet-ef` that `dotnet tool restore` pins.

TimescaleDB support is upstream's `CmdScale.EntityFrameworkCore.TimescaleDB` and `.Design`. Reeve keeps no fork.
A query translation upstream lacks is written host-side against EF's public translator API, and a provider fix goes upstream.

### The backend image builds from the repository root

`backend/Dockerfile` is built with the repository root as its context, because `Reeve.Infrastructure` references projects under `services/adapter-protocol/`. The image carries the host alone. Device plugins are installed at runtime as OCI
plugins and never built in.

## Plugins

### Plugins are drivers; the framework never translates

A plugin owns all vendor-to-canonical translation in both directions. It emits canonical state and accepts
canonical commands. No framework, API or client code parses a vendor key, coerces a wire value or branches on
vendor identity.

### A plugin is trusted code, not a sandbox

For a plugin the permission model is consent, least privilege and an audit trail, not containment. It can
reach past its grants by reflection or its own socket. A plugin escaping its grants is not a vulnerability in itself.

### The backend loads no plugin assembly, and the manifest's section is the only source

The backend never loads the assembly of a plugin into its own process and never starts the program of a native one. It builds a plugin's factory, discovery
matchers, workflow blocks and alert subscribers from the `declared` section of the plugin's
`reeve-plugin.json`: when it reads the installation records, when an instance starts and when a flow opens a scope. The install gate
judges the section and reads no code. The pool reads the assembly, and it does so to check the claim, not to supply it:
a type is described on each pool process before its first use, and the backend refuses the type when the description
differs from the section. The assembly is hashed once per file, length and write time, never read whole to open a scope
or start an instance. A manifest without a section, or with one the backend refuses, makes its type unavailable and its
instances fault with the refusal's text, which for a missing declaration says to update the plugin. For a native plugin the pool starts the program and compares
what it can do with the section. The code that reads
the assembly does not step in for it: no code path falls back to loading the plugin, and a development build without a
manifest is not loaded. The readers of a manifest (the deployment, the requested permissions, the consent judgement and the
update gates) read it whatever its declaration says; the points that
admit code refuse. A plugin instance runs in a pool and nowhere else.

### A facade built from a grant is re-checked against the grant row

A facade resolves the plugin type's grant when it is built. A facade that outlives that moment, such as one held
by a running instance, is re-checked against the grant row when the grants of the plugin configuration change and at
every dispatch. A facade whose grant no longer matches is not dispatched to and is rebuilt. A capability already
handed out through an open socket or handle cannot be recalled.

### Granted is clamped to requested, and the code set is closed

Enforcement reads the granted set only, and the factory clamps it to the requested set at build time. Permission
codes match case-sensitively against a closed list, and an unknown code fails the manifest parse. A required code
must be present when a grant is first created, and removing a granted required code is refused.

### Capabilities are present or absent, never nullable

Every gated capability is a sub-interface fetched from a bag and absent when its code is not granted. The root
facade exposes no service provider, scope factory, raw data-protection provider or raw HTTP client factory. A
plugin probes for a capability and degrades, and never catches an exception to discover a denial.

### A running plugin is dispatched to through the checked accessors

Code that passes a running plugin to a request or background work gets it from the lookups of the instance manager.
Every plugin instance runs in a pool, so each of them answers a proxy, on every replica alike. A proxy is handed out only
while this replica serves the cluster and the pool the instance was observed in is the pool this replica has the type
assigned to. The event sink and the host services of an instance come from `IPooledInstanceHosts`, not from the manager. It
compares the row and the grant again after it has assembled the spec for a start, and refuses the spec when they moved.
This is what makes a disable, edit or grant change hold on every path that reaches a plugin.

### A component is built from the configuration it begins against

An instance start or reload and an alert-subscriber build read the `plugin_instance`
row, its configuration revision and the type's `plugin_grant` state from the loaded `PluginConfig`, not from
PostgreSQL. A request that writes one of those rows does not start or restart a component itself. The work that
follows the change does, on every replica. An alert subscriber is published only through
`IPluginGenerationGuard.TryArm` with the `PluginConfig` it began on, and the spec of an instance only when its row and
its grant are still the ones it was built from.

### No lock is held across a plugin's `StartAsync` or `StopAsync`

A plugin controls how long those calls take. Code that calls them holds no lock or semaphore across the call. Instance
lifecycle runs in the instance's grain in its pool, and a caller that needs the outcome waits for the supervisor's answer.

### Boot never waits unbounded for one plugin's start

The boot starts no plugin instance and waits for none. The supervisor of a pool starts the instances of its types once the
backend has sent it the set, and bounds each start itself. A plugin's `StartAsync` has a 30-second budget, after which the
start fails and the instance is faulted.

### Plugins hold no device state and lease before connecting

A plugin's code runs in one pool. A pool process is
replaced or moved, and a frozen or cut-off process can outlive its replacement until it learns that its silo was declared
dead, so a plugin keeps no device state in memory. It takes the connection-ownership lease before opening a long-lived
connection, polls it, and self-fences when it is lost. A probe failure counts as lease loss. A pooled plugin gets the
same lease from its pool, which grants it for the run of the instance, with no lock on the backend behind it. Only two things
bound an overlap of two copies of a pooled instance: the backend does not start an instance in a pool while the pool it
left answers that it may hold a copy ([the move of a type](plugins.md#a-type-moved-to-another-pool-waits-for-the-copy-it-left)), and a
pool process whose silo was declared dead stops that silo with its instances and starts a new one. The differences are
listed in [plugin authoring](../development/plugin-authoring.md#connection-ownership). Do not build a leader election on the broker or the distributed cache.

### Plugin-derived state keeps the plugin id, never the plugin

A long-lived host component that holds state derived from a plugin (a session, timer, cache or
subscription) keeps the plugin instance id and load number and resolves the live plugin on every call through `IPluginDataFrameRouter`. It never stores the plugin object or any object, delegate or `Type` from the plugin's load context, and a resolve that finds the instance stopped or reloaded ends its work. A stored reference outlives the instance it came from.

### A plugin type id has one form and is compared exactly

A plugin type id is lower case and has no leading or trailing whitespace (`PluginTypeIdForm`). The install refuses
any other form (`non_canonical_plugin_type_id`), the rows keyed by a type id refuse one when they are built, the
managed pool list refuses one, and the migration step refuses a database whose installations, instances, grants,
auto-update subscriptions, workload modules or workload instances hold one, naming the table and the id. Every
database query and lock key uses the stored id exactly: a query site never trims, lower-cases or compares case-blind,
and a requested id in another form names no plugin type. In-memory maps keyed by the type id may still be case-blind;
with canonical ids they answer the same. The `lower()`
unique index on auto-update subscriptions stays as a backstop.

### A plugin's entry, hash, signature and floor come from one resolver

Everything the host reads off a release manifest goes through `PluginEntryResolver`: the hash, signature and
compatibility floor for every manifest kind, and the entry file for a plugin manifest. No other code reads `dllAssetName`, `executable`, `signature` or `minSdkVersion`, so no two gates disagree. A release's build is chosen at load time by `PluginBuildSelector` from the declared builds, the running runtime, the platform and the SDK version the host provides, and every floor is judged by the SDK's `SdkCompatibility.Judge`: a plugin's floor is compared with the SDK this host provides, never with the application version. A manifest that was signed with a retired algorithm is told apart from the manifest text alone, before any strict reader parses it (`signature_retired`).

### The install order is fixed and non-bypassable

Hash verification, then the signature check, then anomaly acknowledgement, in that order. An acknowledgement
satisfies only the last step, is bound to one release and one anomaly set, and triggers a full re-verification.
There are no blanket acknowledgements. An unattended update that resolves an anomalous candidate parks and
installs nothing. Every transition writes an audit row.

### Only the vended HTTP client is gated

The egress guard covers the vended HTTP facade alone. A raw socket or a self-constructed client is ungated.

- An empty host list denies all outbound HTTP. An empty device-type list means all device types.
- Every resolved address is checked at connect. Loopback, link-local, carrier-grade NAT, multicast and
  unspecified addresses are always closed to plugins, and only an exact address on the operator's allowlist
  opens one. RFC 1918 and unique-local addresses are open for any granted host unless
  `Plugins:Egress:LanOnlyThroughOwnerAddresses` limits them to addresses the owner typed. An address literal,
  with or without a zone, is judged by its address and never handed to the resolver, so the verdict does not depend
  on the network stack of the machine the backend runs on.
- Nothing recorded about a plugin call (call log, trace span, issue, blocked-egress row) carries text from the
  path or query, because webhook APIs put credentials there. Records name the host and either the template the
  plugin set or a keyed fingerprint.
- Every refusal of the vended HTTP client is written to the blocked-egress log.
- A plugin in any pool reaches the network through the same checks: its vended client sends every request to the
  backend's proxy, which applies the grant and the address rule at connect.
  The client keeps an explicit proxy with no bypass list and `BypassProxyOnLocal` off, so a loopback or local target
  goes through the proxy and the guard as well.

### A plugin cannot steer its own allowlist

A config field that a plugin's `config:` host token reads is set only by the owner, because the token grants
whatever host the field holds.

- The plugin's `settings` facade refuses, whole, a write that would add, change, empty or drop the field.
- A config or options flow's value counts only when it equals what the owner typed into a same-named Text (or
  default-less Password) step field.
- The host never fills the field from a declared default, and a token resolves only inside a running instance
  against that instance's own config.

### A plugin contributes no frontend code

A plugin ships a configuration schema plus server-driven views rendered generically. Core handlers key on
capability or kind, never on plugin identity. Author-supplied text is rendered quarantined and attributed to the
author, never as product copy.

### A packed project grants its internals to nobody

A project that is packed as a package for code outside this repository has no `InternalsVisibleTo`: not to the host,
not to a test assembly. `REEVE0006` fails `dotnet pack` of a project whose assembly grants it through an
`InternalsVisibleTo` or `AssemblyAttribute` item.

### Plugin contracts are append-only and move in lockstep

The rules for growing a plugin contract belong to the SDK and live in its repository, in
[Plugin contracts are append-only](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/architecture/constraints.md#plugin-contracts-are-append-only):
init-only members on the records plugins construct, default-implemented facade members, ordinals that are never reused,
the public API baseline and package validation. The host takes a new SDK by raising `ReeveSdkVersion`; the host never
changes a contract the SDK ships. A change to a contract record that the host mirrors for the SPA still goes through
`contracts-codegen`, as in [the coding rules](../development/backend-projects.md).

Widening a manifest vocabulary is an SDK release (the manifest reader and the published schema), because anything a
plugin can depend on is in the SDK contract, and a plugin names the SDK that introduced a field as its floor. The host
then updates what only it owns, the consent axis, the client mirror and both path enforcers, with existing hashes
unchanged, and raises `ReeveSdkVersion` in the same change. The stamp committed in `backend/Directory.Build.props` must
be a release version, never a prerelease.

### Sidecars talk to the backend, never to the broker

A managed workload's control plane is a backend-terminated WebSocket session at
`wss://<host>/ws/workloads/{instanceId}`, authenticated by a per-instance bearer token in the header. Sidecars
hold no broker credentials and need one egress, to the backend. The manifest extension validator refuses a
broker key on any workload. Reeve never creates or deletes a network or volume it did not make. It lists,
inspects and connects only.

### Wire contracts serialize through generated metadata

Every SDK package a plugin or workload ships with (plugin SDK, contracts, discovery, BLE decoding and the
adapter-protocol packages) is `IsAotCompatible` and adds `$(ReeveAotAnalyzerErrors)` to `WarningsAsErrors`, so
NativeAOT adapters work. In this repository `Reeve.Api.Contracts`, `Reeve.Domain`, `Reeve.Application` and
`Reeve.Egress` are `IsAotCompatible` with the same errors, so the layers a NativeAOT host is built from carry no
reflection-based JSON.

- A contract bounds a string with `[StringLength]` and a collection with `[MaxItems]`, never `[MaxLength]` or
  `[MinLength]`.
- Every record on the wire is listed in the package's source-generated JSON context.
- A value these four projects store, relay or hash is serialized through a source-generated
  `JsonSerializerContext` in the project's `Serialization/` folder, never through `JsonSerializerOptions.Default`, a
  `JsonSerializerOptions` built at runtime, an anonymous type or the non-generic `JsonStringEnumConverter`. A context
  carries the options its stored form was written with: stored JSON, the relayed payloads and the digests built on
  them stay byte for byte what older releases wrote and read, because builds of adjacent releases share one database.
  A value of runtime type `object` is written only for the types its context lists and refused with
  `NotSupportedException` for any other.
- A generic seam that binds by reflection carries `[RequiresUnreferencedCode]` and `[RequiresDynamicCode]` next
  to a `JsonTypeInfo<T>` overload.

### Reeve owns what its workloads see, and the workload library composes only its two keys

The gateway URL, backend base URL, workload token, `REEVE_API_SCHEMA`, the `reeve` manifest extension and the
`adapter-session` health mode belong to Reeve.

- The bootstrap source never answers `instanceId` or `specHash`, which the workloads library composes, nor
  `workloadHost:<id>`.
- The workload token's credential id is `gateway-token` and the env name is `REEVE_WORKLOAD_TOKEN`. Neither
  changes, or every instance mints a new token.

- The `trustedCaCertificates` answer stays an `UnhashedLiteral`, so a CA list change does not roll every
  declaring workload.

### Retained workload data is matched by label, never by name

Adoption, drift detection and teardown key on the workload-instance label, never on a reconstructed name.
Critical retained data is never auto-deleted, and purge is a manual operator action. A restored claim must exist
or fail, so no path provisions a fresh empty volume in its place, and a retained name has at most one owner.

### The workload settings are Reeve's rows

The orchestrator settings are read from `integration.workload_settings` (one jsonb document per feature) and the
pause from `core.runtime_settings`. Every write takes the advisory lock `WorkloadGatewaySettings_Writers` and writes
the rows and the pause in one transaction. A part the
deployment declares is written by one home singleton and by nothing else
([declared workload settings](workloads.md#declared-workload-settings-are-written-into-the-rows)).

### The pool protocol is private and adjacent builds may meet

The protocol between the backend and `Reeve.PluginHost` is one that nothing else speaks and that is not a contract: it
has no version negotiation and may change in any release. It travels over two carriers, both used by a pool process an operator starts from the backend's image and that
presents a token: the Orleans silo and gateway ports, which speak mTLS with certificates the backend issues, and the pool cluster's HTTP store (`/api/pool-cluster/`), which holds a silo's membership table and grain state. The pool puts its build in its silo's metadata and name, and the backend's clients connect to every active silo whatever its build: during a rolling update the backends and the pools of two adjacent builds meet in one pool. Nothing reads the build to place a call, and there is no compatibility shim and no versioned record: a call between two builds may fail (`malformed_request`, `malformed_response`, a refused call), and the next ensure or the caller repeats it. A pool that has had an active silo of another build than the replica's for more than 10 minutes is named by the pool client fault `BuildMismatch`, and the pool alert carries it. The pool executable ships in the same artefact as the
backend, and nothing but that image and the pool process that presents a token to the backend may start it or talk to it. A change to
a frame or message needs no compatibility shim: a call between two builds that cannot carry it fails and is repeated by the side that made it. While a pool runs a build other than the replica's, a describe failure that would judge a type's build is not kept as a verdict, and the next ensure repeats it. The sides can also differ for much longer than one rollout, as a pool that was forgotten on an old image, and that is the case the fault `BuildMismatch` names.

One part of what the protocol carries is a contract. The records `PluginDeclaration` holds, the factory descriptor, the
parts descriptor and every record they reach, are persisted in a plugin's `reeve-plugin.json` under
`declared.schemaVersion`, and a plugin author's tool writes them for a release that is read long after the build that
wrote it. They are SDK types, and their growth rules and the test that pins them against drift are in
[the SDK repository](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/architecture/constraints.md); the host reads
a section with the SDK's strict reader and takes a new section schema by raising `ReeveSdkVersion`.

### A pool retires a load context, it never only unloads it

Pool code ends a `PluginLoadContext` (from `Reeve.PluginPackaging`) through `Retire`, which unloads the context and
releases `System.Text.Json`'s type caches, never through `Unload` alone. This holds for the context of an instance and
for a type context that the scopes of one build of a plugin type share, which is retired while the pool runs when
it holds no claim (a scope's or a running construction's) and an open of another build of the type or a release has made
it obsolete. A plugin type the serializer cached, for the pool or for the plugin, keeps its context loaded until the
next retire of any context releases the caches, and a pool restarts instances far more often than it exits ([the pool
runs plugin instances](plugins.md#the-pool-runs-plugin-instances), [type
scopes](plugins.md#a-type-scope-is-the-pools-home-of-code-that-is-not-an-instance)). The release is not replaced by
serializer options or a resolver that keep the pool's own calls out of the cache: the plugin's calls fill the same
caches ([the release](plugins.md#the-pool-releases-the-json-serializers-type-caches-when-plugin-code-ends)).

### A pool's cluster store is scoped by its token and nothing the request says

The endpoints a pool uses for its Orleans membership table and its grain state take the pool id from the
authenticated pool token alone, and build the Orleans table and storage of a pool with that id as `ClusterId` and
`pool:{id}` as `ServiceId`. A request type carries no cluster, service or pool id, so none can be trusted by mistake;
a new endpoint of that group takes its scope from `PoolClusterAuthentication` and from nowhere else. A certificate the
backend issues names its pool in the subject, and a silo or a backend client accepts only the subjects
`PoolCertificateValidator` allows.

### A pool process ends when its token is refused

A pool process that is refused with 401 exits with code 5 and never runs on after its token was revoked or rotated or its
pool deleted. The backend starts no process: the workload provider that runs the pool's workload starts it again, with the
current token. A pool the backend does not answer does not exit; it waits and tries again.

### The backend cluster is backend replicas only

The silos of the backend cluster are backend replicas and nothing else, and plugin code never joins it. A pool's silo
belongs to the pool's own cluster (`pool:{pool id}`). The backend cluster's mutual TLS accepts one certificate subject,
`backend-silo`, which the backend alone issues: `PoolCertificateValidator.ForBackendSilo` refuses `backend` and `pool:*`,
and the pool validators refuse `backend-silo`, so neither side's certificate opens the other's port
([the backend cluster](cluster.md#the-backend-cluster)).

### The backend never blocks on a pool call

Every call into a pool is awaited with a deadline and a cancellation token, and the deadline covers the time the call
waits for a free place at the gate: lifecycle, dispose, driver, notification and peer calls, the
open of a scope, the start and ended calls of a flow, the menu read, a discovery scan and an HTTP endpoint request carry
30 s. The camera media origin and plane ingest reads carry 10 s, which the token of their caller still precedes. The
open and the sends of a WebRTC session carry 30 s, and its can-negotiate and its close 10 s. An adapter telemetry or
data frame carries 30 s and its failure leaves the session open, and the gateway's own bound on a stalled dispatch
closes a session only when one envelope's dispatch outlasts it. The
capture of drain state carries the manager's capture budget plus 10 s and at least 30 s, its restore 30 s, and either
failing leaves the reload going without the state. A flow's submit, a view build, a diagnostics collection, a
diagnostics view and an onboarding context or commission carry the caller's bound plus 10 s and at least 30 s (for the
diagnostics calls the bound is the operator's collect timeout, for the onboarding calls the service's context and
commission timeouts). The activation and the delivery of an alert to a pooled subscriber carry 30 s each,
and a publish never waits for them: it queues the alert, and the pump behind it waits at most 30 s per alert for a
replica to be published. The description of a source removal carries its 2 s bound plus 10 s and at least 30 s, its
delivery 30 s plus 10 s, and a health refresh 2 s. The one call without a
deadline of its own is the execution of a workflow block, which the node's timeout cancels, and the end of a workflow
run starts the close of its pool scopes without waiting for them. No `.Result`, `.Wait()` or `GetAwaiter().GetResult()`
in the backend waits for one, and no lock is held across a pool call. The pool blocks in eight places, the data
protector, `IPeerPluginInvoke.GetPeers()`,
`Limits` of the object
storage, the synchronous `Read` of a storage read stream, which waits for the next chunk under the deadline of a call
and fails with `IOException`, and the fetch of the operator's trusted CA roots by `IHostTlsTrust`, because the plugin
contract is synchronous there.

### The backend reaches a pool through one caller

Every call the backend makes into a pool goes through the `IPoolCaller` that `GrainPoolCallers` builds for the pool: a
call on the grain of the instance or the scope, through the replica's client of the pool. It answers a closed
`CallResult` and the failure mapping below it turns each case into the exception the caller knows. A pool the replica has
no connected client for fails the call with `session_ended` and the reason, without sending anything. That caller sends
the calls of instances and scopes through a gate, one for each pool on each backend replica: a call beyond 48 at once, or
beyond 16 of one owner, waits in the backend instead of being sent and refused. Adapter
frame calls take no such place; they have a lane of 8 of their own. Feeds, the describe of a type and the
open, the probe and the close of a scope are grain methods that take no such place. A new caller takes
`GrainPoolCallers` and never a client or a grain reference of its own, because a call that passes the gate by is refused
as `busy` in a burst.

### A call that waits for a workload's answer holds no place that reading the answer needs

A workload session is read one frame at a time, and the answer to a command arrives behind the frames the workload sent
before it. A call that itself waits for that answer therefore never holds a place that delivering those frames needs, in either
direction, however many instances are busy. From the backend to a pool, the adapter frame calls have the class
`WorkloadFrame` with a lane of its own, apart from the places of commands, blocks and flows. From a pool to the backend,
an awaited workload command runs under the work `workload-answers`, apart from the places of the instance's other host
calls, among them its device reports. A new call that waits for a workload's answer keeps this rule. A call that waits for
it indirectly, such as a peer call or a command a plugin sends to another plugin's device, holds an ordinary place; the
limit of 16 for one owner and the call's deadline bound what such calls can hold up.

### A host endpoint serves an instance on any replica and a binding on its own

A pool performs no authorization. A `host.*` call names the subject it acts for, an instance id or the subject id of a
type scope, and `HostEndpoints.Handle` checks it before any handler runs, in one of two ways:

- A call of an instance carries no binding, and any replica serves it. `PooledInstanceHosts` admits it when the instance
  is enabled, its type is not uninstalled and is assigned to the pool whose observer took the call, and builds the host
  services from the configuration this replica holds. An endpoint must not keep anything about an instance that another
  replica would need for its next call.
- A call of a type scope or of a camera viewer carries the id of its binding in the request meta (`binding`, a `Guid` in
  `N` format), and only the replica that issued the binding, its home, can serve it. The endpoint resolves the binding
  among its own and checks that the subject the request names is the binding's.

A failure of either is refused `instance_unknown`, and a kind of binding the target does not accept
`facade_not_granted`. A target that serves only one kind says so with `BindingKinds`. The pool a call came from is the
pool of the observer that took it, never one the message names. Within one pool the backend cannot tell which code made
a call: plugin code can name any instance and any binding of its pool, so the unit of isolation is the pool process and
never the instance or the scope ([the pool process is the unit of
isolation](plugins.md#the-pool-process-is-the-unit-of-isolation)). These checks are the only ones an endpoint makes of
the caller: an endpoint set never makes its own, and a new host call reaches the backend through `HostCalls` in the pool
and `HostEndpoints.Handle` in the backend.

### A pooled instance has no home in the backend

Nothing ties a pooled instance to a backend replica: no spec binds it to one, no replica holds state it needs, and a
replica that stops, dies or is replaced restarts no instance. A home belongs only to work that lives in one backend
process, a type scope and a camera viewer ([who drives the supervisor](plugins.md#who-drives-the-supervisor)). A pool
repeats a host call on another replica only when nothing was delivered or when the call is marked as repeatable
(`PoolRoute.Instance.MayRepeat`), which only a call may be that has the same effect twice; any other call that was sent
and not answered ends as "whether it took effect is not known".

### What a pooled binding has open in the backend is a handle keyed by the binding

A read stream, an upload, a key listing or anything else a binding opens in the backend and uses over several calls
lives in `PooledHandles`, keyed by the `PooledBinding` object of any kind, never by the subject id, and a call that
names a handle looks it up under the binding it arrived with. The handle and upload caps and the subscription cap count
per binding. A resource passed to `PooledHandles.Open` belongs to the registry from that call on, even when `Open`
refuses it, and the registry disposes it; the caller disposes it no second time. The registry closes everything of a
binding when the binding is unbound, so a handle does not outlive its binding ([a pooled instance's handles
and object storage](plugins.md#a-pooled-instances-handles-and-object-storage)). A WebRTC session of a pooled camera
plugin is such a handle, kept for the life of the session and never closed for being idle, and the callback that tells
its viewer the pool is lost is registered on the binding's `Ended` token, which is cancelled before the handles close
([WebRTC sessions](plugins.md#a-pooled-instances-webrtc-sessions)).

### The ordered calls of one instance, scope or viewer share a lane

Baseline calls from a pool to the backend that belong to one instance, scope or viewer, the audit, device event and
issue calls, carry its id as their lane (`PoolOwners.Lane`), and the pool sends the next call of a lane only when the
one before it has finished. Calls of different lanes run concurrently. The signals of a WebRTC session are such calls:
the backend's handler of `host.camera.signal` only queues the signal for the session's sink and answers, so the lane
orders the signals of a session and a slow viewer holds none of it. Calls from the backend to a pool carry no lane and
are not ordered with respect to each other.

### A host endpoint asks the binding's own host services for its facade

A `host.*` endpoint that serves a gated facade gets the facade from the host services bound to the binding with
`TryGet<T>()` and calls it. It never builds a facade, a store or a scope of its own, so the grant, the device type
scope, the ownership checks and the audit of a pooled plugin are the ones of the host services bound to the binding, and
a facade the host services do not hold is refused `facade_not_granted`. The pool performs no authorization or ownership
check of its own: a stub turns a call into a request and the answer back into the SDK's result. The `host.script.*`
endpoints are the one exception: `workflows.script-host` grants no facade, so they check the grant of the binding's
host services themselves, refuse a binding without it `permission_denied`, and build the script host as the owner of the
run pinned to the binding, so its ownership checks and audit are that user's.

### A facade failure crosses as a code and named values

A facade that throws fails its call with a code, a message and at most 8 named string values, mapped by
`HostFaultMapping`; a serialized exception, a stack trace or an inner exception never crosses. The pool re-creates the
SDK or BCL exception the code stands for, and every other code becomes an internal `HostCallFailedException`; the codes
that do so are one list beside the mapper, and a test fails for a code that is neither mapped nor on it. A reached
per-binding limit is one code, `limit_reached`, whatever the resource. A secret, such as an OAuth token, a client
secret, a push token, a cache or settings value or a password, never enters an error message or error data on either
side; an error about a value names its type or its key, never the value.

### A pool-to-host call that can run long carries no lane

A call from a pool that a plugin awaits and that can run long, such as a peer call, an awaited workload command or a
catch-up, carries an owner and no lane, so it neither waits behind the binding's device events nor
holds them up, and two pooled plugins that call each other never wait on each other's lanes. A call that carries a
timeout of its own has a deadline of that timeout plus 10 s, and every other call has 30 s, except `host.script.workflows.trigger`, which has no deadline because it waits for the
workflow a script starts to end. That call runs under its own owner, the type's owner with the work `script-triggers`,
so a waiting trigger never holds a place of the type's other host calls. Waiting triggers still hold places of the
pool's 48 outbound calls, at most 32 of them, which leaves the other owners of that pool 16. An awaited workload
command runs under the instance's owner with the work `workload-answers`, with 16 places of its own for each instance
and at most 32 for all of them. Each owner, an instance or the code of one
plugin type (`PoolOwners`), has at most 16 outstanding calls in each direction, so a
long call cannot take the places of other owners. A block of a run that a script started is refused with
`plugin-block-nested-places-taken` when every one of the 16 block places of its type, or of the 32 block places all types
share, on the replica that runs the workflow is taken, instead
of queueing behind the blocks that wait for it. A call has one of three classes: ordinary, urgent (8 places) or
workload frame (8 places, the backend's adapter frame calls only).

### The pool never resolves a name it sends to the proxy

A pooled plugin's HTTP client hands the proxy the host name as it is, and the proxy's guard resolves it once, in the
backend, and dials the addresses it checked. Nothing in the pool process resolves a name it then asks the proxy to
reach, and nothing in the backend dials a name a second time, so the grant and the address rule are judged on the
same answer. An address literal is never resolved, and a SOCKS request that names an IP address as a domain is a
protocol error. The proxy's own host name is the exception: the pool process does not check the proxy address it is sent,
and the framework's handler in the pool resolves a host name there, because the backend is the authority of the grant.
Destination names still go to the proxy unresolved.

### The proxy never accepts a connection without credentials

The pool egress proxy offers username and password authentication and no other method, even when a client offers only
"no authentication". The password of an instance is derived with ASP.NET data protection from the pool and the instance,
so every replica can check it without having issued it, and is accepted only while the instance is enabled and its type
is assigned to that pool. The password of a type scope is random, held in memory by the replica that opened the scope,
valid there only and refused once the scope is closed or its open fails or is cancelled. Connections end when their
binding is unbound. Another binding of the same pool can read a binding's credentials in the pool. They cross the pools'
network in clear and protect one binding and its allowlist, and so do every destination host name and port and the whole
request and answer of a plain-HTTP target, which TLS on the pool's gateway URL does not cover. A connection is judged
against the grant of the binding its credentials name, never against anything the client sends. The proxy has one
listener, started only when `Plugins:Pools:EgressProxy` is set; it serves every pool. Port 0 is
accepted only on a loopback listen address, where the system chooses the port. A scope is told the advertised address of
its home, an instance asks the pool for the address of a live replica at each request, and a binding with an egress gate
is refused while no address is configured. The lines of the listener name the end point it belongs to, and the pool
process's warning for a request that failed because it could not reach the proxy names the proxy by host and port; the
pool process writes it to its own output under the binding's category when the instance's minimum log level admits a
Warning, so it is read in the pool's log and not in the backend's.

### A report from a pool is never trusted to clear what the backend observed itself

A pool reports certificate rejections and acceptances for its bindings, and the backend takes a report only for a host
and port the binding's grant admits. It files the report under a subsystem of its own (`plugin:{type}:{id}:pool`,
the id being the one the binding's host services were built for), apart from the subsystem the backend's own
clients use for it, so what a pool says can neither raise nor clear an alert the backend raised from its own
observation.

### Capability interfaces are read through `PluginCapabilities`

Code that needs a plugin's or a factory's optional interface asks `PluginCapabilities.Of<T>` or
`PluginCapabilities.Has<T>`. A cast fails for a proxy, which implements only the interfaces its pool reported and
answers the others through `IPluginCapabilitySource`.

## Devices and canonical contracts

### The canonical vocabulary is closed and core-owned

Device types, capabilities, value kinds, enum tokens and units are a closed set of typed records in the shared
contracts package. A plugin maps its vendor vocabulary onto it and cannot invent a capability. Never hand-edit
the generated backend catalogue or client mirror. Regenerate both with
`dotnet run --project backend/contracts-codegen -- generate` and commit them. The `contracts-codegen` CI job
runs `check` and fails when a committed file differs.

### Canonical device contracts are append-only

Canonical records grow by addition only. The capability-kind enumeration is stored by numeric ordinal in
descriptors and scene actions, so never insert, reorder or reuse a member. A retired ordinal stays reserved.
Never add a write-only capability key with nowhere to route.

The same holds for every enum stored by ordinal (`CapabilityKind`, `DeviceType` and others). Storage stays
numeric even where the HTTP surface uses strings. Reads accept both forms and refuse an undefined value. An
ordinal this build does not know is skipped and the rest of the device stays usable. Other persisted identity
strings are frozen the same way, such as an alert fingerprint and the JSON naming policy of stored backup-code
rows. Where no safe default exists the producer chooses explicitly: a cover position is required, and `null`
means unknown, never `0` as closed.

### Capability keys are contract identifiers

A capability key is a dotted path rooted at the lowercase device-type name, and a channel member is
`<type>.channels[<number>].<leaf>`. The plugin assigns each channel an opaque integer number and a stable
`SourceId`. Numbers are unique within a device, stable for the channel's lifetime, never reused for another
`SourceId` and never derived from list position. Keys are persisted by scenes, automations and workflow blocks,
so a rename is a contract-versioned change. Never make the bare channel-list key settable. A command against an
index the descriptor does not declare is refused.

### The availability descriptor is the only statement of what an instance exposes

Presence, controllability, render label and value domain come from the per-instance availability descriptor.
Never infer support from a non-null typed member, since `null` can mean the device has not reported yet. A
capability absent from the descriptor is neither rendered nor commandable. A re-declaration carries the whole
descriptor, because the stored snapshot is replaced wholesale. The server validates commands against the
declared domain, and clients render strictly from it.

A control that must hide diagnostics asks the capability's catalogue role (`capabilityRole(key)`
in the SPA, `CanonicalCapabilityRoles.Resolve` in C#), never vendor property names.

### Values cross the driver boundary already canonical

Every numeric value is in its canonical unit and every enum value is a canonical token from a
catalogue-validated map. Vendor scales (millivolts, centi-degrees, mireds) are converted inside the driver. A canonical value with no
declared wire form throws rather than being guessed. A state parser that cannot type a message returns nothing so the raw path takes it. A plugin-declared range outside the canonical range is dropped.

### Unmapped vendor properties are an escape hatch, not a promotion path

A vendor field with no canonical capability surfaces as a structured unmapped property (vendor key, value type,
value), readable and writable from raw-property paths and never consumed by typed features, scenes, triggers,
dashboards or bridges. A reusable capability gets a proper contract change instead.

### There are two ways to write to a device

`POST /api/devices/{id}/canonical-commands` carries a device type plus an ordered list of canonical capability
assignments and is the primary path. `POST /api/devices/{id}/raw-properties` is the untranslated hatch for
unmapped vendor properties. There is no free-form command endpoint. A plugin that has not opted in to typed
commands makes the canonical path refuse the request.

### Logical devices are the addressing layer

Automations, scenes, widget bindings, helpers, per-user grants, favourites, telemetry, history, device events,
bridge exposure and mobile all key on the logical device. A device source is one feed from one plugin instance,
addressable for naming, health and diagnosis. A logical device owns one or more sources and a failover policy.
Merging is allowed only between sources of the same device type, duplicate suggestions are advisory, and nothing
merges on a heuristic, because a wrong merge breaks every scene, automation and grant that pointed at the
device. Merge and detach are operator actions that name their blast radius first. A command sent to a source
bypasses failover.

### State is stored per source

The state of each source is the canonical typed state (the only state non-plugin code reads) and the raw vendor payload
verbatim. [The device grain](cluster.md#the-device-grain) holds the current one, and the source's current-state row
follows it. The row also holds that source's capability descriptor. Reading the raw payload above the source
boundary is a layering violation.

### A camera event's source does not matter

Host code that consumes camera events or motion never branches on which plugin, plugin type or instance produced
them. Camera motion is decided only at the motion gate. `camera.motionStarted` and `camera.motionStopped` are
published only by the camera's motion grain, one pair per stretch. A replica that dies during motion loses the stop of
that stretch.

### Realtime ordering rules

- Ingestion is serialised per source. A state report older than the held one does not publish its value to the
  realtime notification or either state feed, though telemetry still appends. The device grain compares the source
  times, one report after the other, so it also rejects an older report from another replica. A consumer that orders
  one device's state across replicas uses the per-source state version, never a capture time.
- A plugin instance hands the realtime push of a state to the instance's realtime queue after the device grain has
  accepted the state. The current-state row and the history are stored later, so whoever reads the
  state because of a push asks the grain, or lays the unwritten rows over what it read. The instance never awaits a send or sends inline beside the queue. The queue is bounded, drops its oldest push when full and counts the drop, since a push is a hint the client can recover from and a reading is not.

### A bridged cluster is declared before it is written

A Matter mapper that writes a cluster must have declared it on the endpoint plan, because an endpoint rejects a payload block for an undeclared behaviour and rolls back the whole frame. The two mapping directions cover the same attribute set, and an observer for an attribute the other
direction also writes needs an echo guard. `services/matter-bridge/test/mappingCoverage.test.ts` requires the mappers to cover the canonical catalogue.

## Data and persistence

### One database holds everything

PostgreSQL with the TimescaleDB extension is the only persistent store: devices, accounts, permissions,
workflows, scenes, dashboards, integration metadata, the audit trail and all time-series history. Broker
retained messages are advisory. Any new high-write table is a hypertable, never a plain table.

### Telemetry carries no foreign key

Telemetry hypertables hold the logical-device identifier as a plain indexed column with no foreign key, since a
foreign key onto a hypertable is not viable at these volumes. Nothing cascades from a device to its telemetry,
samples, state events or event logs. Removing a device aggregate means removing every key-less dependent first
and then letting the real foreign keys cascade. A constraint violation is translated into a conflict response,
not a server error.

### A hypertable's key includes its time column

Every hypertable's primary key holds its time column, because the extension rejects a unique index that omits the
partitioning column. Where rows have no key of their own it is the time column plus the surrogate id. Hypertables, the continuous aggregate, its refresh policy and the
compression and retention policies are declared on the model and emitted as typed operations, so any context
that applies a migration registers the TimescaleDB provider. Realtime aggregation on the continuous aggregate stays off.

### The schema is a migration chain, applied at boot under a lock

The host's schema is a chain of migrations in `backend/src/Reeve.Infrastructure/Migrations` with one model
snapshot. The first, `InitialSchema`, holds the operations EF Core cannot express: `lower()` indexes, the
retention policy, workflow foreign keys and indexes, and the `dashboards.view` grant. The cluster, workflow and
workloads libraries own their tables and histories. A host migration neither creates nor alters a library table, though it
may add a key or an index on one, so the library chain runs first. The boot order is the cluster runner, the
workflow migrator, the host migrations, then the workloads migrator.

The API applies pending migrations at startup, then runs seeders. One replica takes the
boot lock (`SessionLocks`, a session advisory lock) while the others wait for it, so operators need no separate
migration step. The [start check](cluster.md#the-start-check) decides whether a build may migrate: it refuses a database
that is newer than the build, and a pending migration while another backend runs.

Raw SQL inside a migration is line-sensitive. The idempotent script rewrites any line whose first token is `SELECT` into `PERFORM`, unless the body starts with `CREATE`, `ALTER` or
`DROP`. A `SELECT` that belongs to a larger statement (`INSERT … SELECT`, a CTE, a subquery) must not begin its
own line, and a standalone `SELECT some_function(…)` must not share a body with leading DDL.

### Hand-written SQL needs a reason LINQ cannot meet

EF Core is the only query translator. A statement is written in LINQ unless EF cannot express it:

- advisory-lock statements and row locks (`FOR UPDATE`, `FOR NO KEY UPDATE`, `FOR SHARE`, `FOR KEY SHARE`,
  `SKIP LOCKED`);
- `INSERT … ON CONFLICT` upserts that `Upsert` of FlexLabs.Upsert cannot express (a jsonb merge, the `unnest` batch insert, an entity split over two tables), and `UPDATE … RETURNING` queue claims;
- recursive and data-modifying CTEs, window functions and ordered-set aggregates;
- a FROM-less read of the database clock and jsonb merges over `jsonb_object_agg`/`jsonb_each`;
- statements against tables outside the context's model, ADO.NET that runs before the service provider exists,
  and catalogue queries, DDL and DML on TimescaleDB internals.

Such a statement stays SQL text, read through `FromSql` or `Database.SqlQuery<T>`. An upsert that writes the row it was given goes through `Upsert`, as one `INSERT … ON CONFLICT DO UPDATE`. LINQ never moves work out of
the database: no client evaluation and no load-modify-save of what one statement did, because a split
compare-and-set is a race. An upsert never lowers to `MERGE`. Converting a statement to LINQ keeps its rows,
lock mode and single-statement atomicity, and `tools/sql-plan-compare` compares both plans. A new sequential scan on a large table, more chunks touched, more round trips or a slower median means the statement stays.

### Advisory locks

The host takes an advisory lock through `Reeve.EntityFrameworkCore.AdvisoryLocks` (`AdvisoryXactLockAsync` on the
context's transaction, `AdvisorySessionLock` in `SessionLocks`), never a hand-written `pg_advisory_*` statement. The
package throws outside a transaction, so a call site that may run on the in-memory provider keeps its provider
guard. `ObjectStorageAuthority` stays raw.

The host passes its own keys explicitly: a SHA-256 name hash (`SessionLocks.KeyOf`, the `*AdvisoryLock.Key` classes)
through `FromRaw`, and a prefixed text name through `FromHashedText`. A key already in use is never moved to a
namespace. Namespace ids are part of the lock identity and are never reused or renumbered. A new namespaced key
registers its namespace in the composition root.

| Id | Name | Owner |
|---|---|---|
| 1 | `reeve.host` | this repository |
| 2 | none | not to be used again |
| 3 | `reeve.workflow` | the workflow library |
| 4 | `reeve.workloads` | the workloads library |
| 21061 | none | not to be used again |

No code takes a session advisory lock outside `SessionLocks`, which the start and the workflow sweeps use. A session lock
ends with its connection, and the work under it does not notice, so it guards only work that another replica may repeat.
Exclusive work is a [grain](#exclusive-work-is-a-grain), and a short critical section takes the transaction-scoped form.

### A pooled connection keeps no session state

The backend's connection strings set `No Reset On Close=true`, so Npgsql does not clear a session before the pool hands
it to the next caller. Whatever a statement sets for the session therefore stays for whoever comes next. On a pooled
connection use only what ends with the transaction: `SET LOCAL`, `set_config(…, true)`, a transaction-scoped advisory
lock, `ON COMMIT DROP`. Never use `SET`, a session advisory lock, `LISTEN` or a temporary table that outlives the
transaction there. Work that needs a session opens an unpooled connection, as `SessionLocks` does.

### A lost race is told apart from contention only by `DatabaseContention`

Code that reads a failed save as "another writer got there first" decides it with `DatabaseContention`
(`Reeve.Infrastructure.Persistence`): `IsLostOptimisticRace` for a concurrency-token loss and
`IsSerializationFailureOrDeadlock` for SQLSTATE `40001` or `40P01` anywhere in the exception chain.  A serialization failure or deadlock is not a lost race: retry
loops do not retry it and the API answers 500. A `catch` of `InvalidOperationException` around database work
excludes `IsDatabaseFault`, so an outage does not read as a domain refusal.

### Device names change only through change tracking

A logical device is renamed or deleted by loading it and calling `SaveChanges`. That rules out a bulk
`ExecuteUpdate`/`ExecuteDelete` on the set and raw SQL that updates, deletes from or truncates `logical_devices`.
The copies of the devices and the open screens learn of a rename from that save. A logical device is hard-deleted only through
`LogicalDeviceRemoval`.

### Backup is the infrastructure's job

Operators back up the database with the tools they already use, and moving an installation is a database restore on
the new host. Keep it so: the application gets no backup, restore or whole-installation transfer of its own. See
[backup and restore](../operations/backup-and-restore.md).

### Retention and destructive steps fail closed

Any retention window read from configuration is range-validated at startup, since a zero or negative value would
erase the table at the next tick. A retention sweep repeats its expiry predicate in the final delete, so a row
renewed after the candidate scan is kept. A destructive delete-and-swap is gated on an explicit changed signal,
never on a row count, and an unresolvable upstream leaves the live data untouched.

A gate in front of a user-visible or safety-relevant effect (state freshness) admits on any answer it cannot act on and logs once. A step that
deletes or rewrites durable data (the blueprint catalogue swap, the object-storage switch, the media-plane
sweep, device-model rewrites) refuses on anything unconfirmed. Duplicates are preferred to silence, and inaction
to loss.

### Non-rollbackable side effects happen after the commit

An external side effect that cannot be rolled back, such as an object-storage write or a bulk statement that
commits its own transaction, happens after the owning transaction commits. Where a bulk statement must be atomic
with a later save, wrap both in one explicit transaction. A conflict pre-check is taken inside the transaction
that acts on it.

### What follows in another domain is a business event

A change that is all there is to do is one write in one transaction. When another domain has to follow it, the operation
raises a business event and that domain writes its own data in a transaction of its own. The event is stored when a
lost one would leave two tables disagreeing. It is direct (published after the commit, never repeated) when only
something like a screen or a trigger would miss it.

- An event says what happened and to which objects, once for all objects of one operation.
- The operation calls `IBusinessEvents.Raise` with its own context, inside its transaction, and saves it with
  `SaveChanges`. The event then exists exactly when the change does.
- A handler writes only the data of its own domain, through the context it is given, and never commits. What must wait
  for the commit goes to `AfterCommit` and may be lost. A handler that fails is run again, so it catches nothing.
- The name of an event and the name of a domain are stored. Neither is renamed.
- A new stored event, or a new domain that follows one, ships in a release with a migration, an empty one if the release
  has no other: a dispatcher of an older build deletes an event whose follower it does not know.

### Security-sensitive reads stay on the primary

The read-only context bound to a lagging replica is injected only into services classified replica-safe:
analytics, device and location history and utility aggregation. Lists of configuration (devices, rooms, scenes,
dashboards, meters, tariffs) read the primary, so a list shows a change its writer just saved. Authentication,
authorization, security and rate-limiting reads, and every read-after-create, go to the primary. A revoked token
or stale permission served from a lagging replica is a security defect.

The one exception is the token on the two calls a pool's silo repeats every 15 s: reading the pool's membership table and
writing its own alive time. They take the owner of the token from the configuration in memory. A replica that has not
loaded a rotation or a deletion yet still takes them with the old token, which shows the addresses of that pool's own silos and moves
an alive time in its own rows. Every other call of a pool, the certificate, the grain state and a row of the table
included, reads the token from the primary.

### Secrets at rest use purpose-isolated protectors

Each subsystem encrypts through its own data-protection purpose over a database-backed key ring shared by every
replica. A purpose string is part of the data format, so changing one invalidates every ciphertext under it. The
per-plugin purpose embeds the plugin type and instance. Never derive an at-rest key from the token signing key
or by protecting a fixed value.

Only the key bootstrapper calls `CreateNewKey` with immediate activation, under its advisory lock, so two
replicas never create keys neither can read. The application discriminator is the content root (`/app/` in the
image) and is never set explicitly, because changing it makes every ciphertext unreadable.

### Every commit that changes a device ingest view reaches the cache

A device ingest view outlives a batch and has no lifetime: one that is not told of a change stays wrong until the
device changes again, messages are reconciled or the replica restarts. So every commit that changes a field the view
loads [announces it](#configuration-writes-are-announced-from-the-statements-themselves) as a change of the device,
the source or the device's findings, and a follower on every replica drops the views concerned. A change without ids
drops every view. A removal without ids drops none, because the reloaded `Devices` group replaces the records the views
are checked against. A change written in SQL by hand, past Reeve, is not seen.

A view also holds the stored captured and last-seen times of each source, read with it, and a slot for the rows of
`device_capabilities`, filled on demand with one read for all the views that lack it. A write that changes those rows
drops the view like any other change, and a write that changes nothing must not: dropping a view also forgets what was
checked for a [repeated announcement](device-model.md#a-repeated-announcement-is-skipped), so an unchanged announcement
would be checked again forever. A fill that finishes after its view was dropped stays on that view. The stored times
the device state writer moves do not drop a view; the device grain holds the newer captured time.

No configuration group reads `device_capabilities`; a write of it announces the device that holds the row. A raw or bulk
write names that device in its declaration, and a move of rows names both devices. A declared raw command announces even
when it changed no row, so the writer compares with the stored rows first and sends a statement only for those that
differ.

The read of one device and the bulk read answer from these views, the configuration and access state and the device
grain, and query no device table of their own. A field added to that answer is held by one of them.

### Change-only telemetry forgets a source another replica wrote

Change-only telemetry is judged against the values the receiving replica remembers. Every state the device grain accepts
raises the version of its source, and ingest passes that version to `TelemetryLastValues.Observe`, which drops the values
of the source when the version does not follow the last one seen. A path that raises the version without observing it
costs one extra row, and so does a new activation of the grain that reads the database; a path that stores telemetry
without raising it would leave another replica skipping a changed value.

## Host composition

### Boot validates options before it migrates

Every `ValidateOnStart` registration and every other `IAsyncStartupValidator` runs before the first schema step,
so a misconfigured host fails before it touches the database. A provider with no startup validator is refused,
and so is one registered only under the synchronous `IStartupValidator`, which would make the host skip the
asynchronous ones.

A replica that starts and the sweep run the same schema path in one order: the
[start check](cluster.md#the-start-check), then the cluster
library's schema, then the remaining chains in the order given in
[the schema section](#the-schema-is-a-migration-chain-applied-at-boot-under-a-lock).

### One clock

The host registers one `TimeProvider`, the workflow clock, and code that schedules or ages anything reads it. A concern that must follow real time, such as the camera motion gate or media tickets, names the wall clock explicitly.

### Hosted services stop in reverse registration order

The backend silo stops after every other hosted service, so a service can still call grains while it stops.

### A grain decides nothing about a run's or a budget's state

A grain of the backend cluster decides only when and where to call. Every transition of a run or a budget is a call into
the workflow library's kernel or run store, whose tables stay the single truth, so a grain lost with its silo loses
nothing of a run or a budget that the next activation cannot read again. A workflow grain never awaits a run grain. A
grain interface or serializable type carries `[Alias]` on itself and on
every method, and it changes as [a message between replicas](#a-message-between-replicas-stays-additive) does
([the backend cluster](cluster.md#what-a-grain-decides)).

### Grains reach the application only through the bridge

A backend silo hosts only the grain classes of its explicit allow-list of assemblies (`BackendSilo.GrainAssemblies`) and
the assembly of Orleans' runtime: the grains of `Reeve.PluginHost` are never placeable on it. A grain reaches a service of the main host only
through what the backend silo forwards: a singleton recorded with
`AddBackendSiloService<T>()`, a main-host scope from `IApplicationScopes` for a scoped service, and the workflow clock from
`IApplicationClock`. The main container registers no `IGrainFactory` and no `IClusterClient`; code in the main host reaches
the silo through `IBackendCluster`. Grains live in `Reeve.Infrastructure`, the one assembly on the list, each in the folder
of its feature. The silo's own `TimeProvider` is the wall clock Orleans needs, an
explicit case of [one clock](#one-clock), as is the certificate of the silo, issued on the wall clock. `IApplicationScopes.Open()` returns a full
scope, so a grain resolves from it only the scoped services of its own feature, and review holds that ([the bridge](cluster.md#the-bridge-to-application-services)).

### Exactly one in the home is a home singleton

Work that must run once in the home, whatever the number of replicas, lives in a grain with the key 0 that derives
from `HomeSingletonGrain`. A new one needs three things: a grain interface of its own that extends
`IHomeSingletonGrain`, a class that names its work in `Configure()` with `Every(name, period, work)`, and one
`AddHomeSingleton<TGrain>()` with that interface where the feature registers its services. Every replica then makes
sure at its start that the grain runs, and asks again every 5 s until it has answered once. A reminder wakes the grain
every minute, which is also what starts it elsewhere after its replica has left. No feature adds a lease, an ownership
row or an election of its own.

Periodic work of the home needs no singleton of its own. It is a
[maintenance step](#periodic-work-of-the-home-is-a-maintenance-step), which the one maintenance grain runs. A new home
singleton is for work that has to keep state or connections between its runs.

A piece of work of `Every` runs at once and then per period, and never overlaps with itself. One that throws is logged, shown by
`Report()` and runs again at its next period. It passes on the token it receives: the token is cancelled when the
grain stops, and the stop waits for the work to end, so work that ignores it holds up the stop of the replica. What a
grain needs around its work goes into `OnStartingAsync` and `OnStoppingAsync`; a start that throws fails the
activation, is not followed by a stop and is tried again.

Two copies can run while a silo is dying, because the replica that is cut off does not know yet that it was replaced. One
that is [cut off from the database](cluster.md#a-silo-cut-off-from-the-database) learns it only when it reaches the
database again. Work whose effect must not happen twice therefore claims it with a conditional `UPDATE` in the database
first. No secret goes into the state of a grain, which is stored in plain text.

### Periodic work of the home is a maintenance step

A new periodic job that must run once in the home is a class that implements `IMaintenanceStep` and one
`AddMaintenanceStep<T>(name, period, timeLimit)` line ([how to add one](cluster.md#adding-a-step)). It brings no loop,
timer, lease or retry of its own.

- A step can be repeated at any time and can run twice at once. Its effects are idempotent or claimed with a
  conditional `UPDATE`.
- A step throws when it fails, so that the failure is shown and raises the alert. It never logs an error and reports
  success.
- A step passes on its token, which fires at the time limit and at the stop of the process.

### A grain that syncs a repository is never called back

Work that excludes a second run for the same thing, and that no other thing has to wait for, is a grain with that thing
as its key. The repository sync grains (`IRepositorySyncGrain`) and the sign-in grains (`IPluginOAuthGrain`) are such
grains. They are not reentrant. Sync calls go from an index to its repositories and from a repository to the
installation of plugin updates, never the other way: code that installs or updates a plugin does not start a repository
sync. A sign-in grain answers how the refresh ended, never with a token.

### A storage switch copies only after every replica refuses writes

Code reaches the object storage through `IObjectStorage`, which reads the active backend and the open switch from the
replica's memory on every call. A caller does not remember the backend or the answer of an earlier call. A write or delete is refused with
`ObjectStorageMigrationInProgressException` while a switch is open, and the caller passes that on as "try again later".
The switch copies only after every active replica has confirmed that it knows the switch, and the last step is one
conditional update of an unfinished switch ([switching backend](data.md#switching-backend)). A replica that does not
answer fails the switch; it is never skipped.

### The silo lives as long as its process

The silo of the backend cluster is active before the web server and every other hosted service start, and the process ends
when its silo cannot start or is declared dead. No code restarts a silo inside a living process
([start and stop](cluster.md#start-and-stop)).

### Which singletons may live on one replica

A few singletons outlive requests on one replica. They are the camera codec memory, the remembered origins of camera stills, the media plane's hardware probe and decorator and the repairs orchestrator. Anything else kept in one replica's memory is a
[multi-replica hazard](#no-correctness-critical-state-in-one-replicas-memory). A mutable per-process coordination
dictionary in the infrastructure layer is either propagated through the cluster or safe to lose with its replica.

### The host never replaces the static logger

The host configures Serilog with `preserveStaticLogger: true`, so each host's pipeline is scoped to that host. A
host that overwrites the static logger disconnects the sink of the host that started it.

## Concurrency and multi-replica operation

### No correctness-critical state in one replica's memory

Persist correctness-critical state to shared infrastructure. A local cache is fine only if it can be rebuilt from the shared store and tolerates a cold start. Never derive a cross-replica idempotency key from a per-replica stamp such as a capture time or a new row id: use the device-reported timestamp, or a hash of the raw payload, so the same event looks the same on every replica. Fleet-wide settings written at runtime go to the shared settings table, never to a file, because each pod has its own volume.

The current state of a device is exempt, also where something decides on it, such as a lock, the privacy flag of a camera or a presence. [The device grain](cluster.md#the-device-grain) holds it and PostgreSQL gets it later, so a replica that is lost takes the last moments of it along, and the next report of the source brings the state up to date. The value and evaluation status of a helper are exempt in the same way: [the helper grain](cluster.md#the-helper-grain) holds them, a condition or an expression decides on them, and a replica that is lost takes the last moments of them along. No later report brings a value set by hand back. A listener of the state feed never waits for a helper grain, because the grain announces a change while it takes it. The [history of devices](data.md#telemetry-ingest) and the [command log](data.md#the-command-log) are exempt too: a replica holds them for up to a second, or for as long as the database is away, and one that is lost takes along what it had not stored. Nothing else is exempt: health and descriptors are stored before they count.

### Access data is read from the `access` state

What a user may see or do is decided from the `access` state the replica holds, through `IConfigView<AccessState>`. The rules live on `AccessState` alone; `IAuthorizationService` and `DeviceAccessContextProvider` ask it, and a feature service neither repeats a rule nor keeps a copy, so a change is visible as soon as the replica has reloaded the state. A user the state does not hold has no rights; only the grant source of a session or of a token's owner asks the database for such a user. Whether the owner of a personal access token is active is read with the token's row. The household time zone is the one input from another state, the home. A replica without a loaded state refuses an access check with 503 and skips a push. A replica cut off from the database decides from the last state it loaded.

### Exclusive work is a grain

Every replica, a single replica included, is a silo of the backend cluster. Reeve keeps no membership table, elects no coordinator and keeps no assignment map. Work that must run on one replica is a grain, whose one activation Orleans places: periodic work is a [maintenance step](#periodic-work-of-the-home-is-a-maintenance-step), and work that has to keep state or connections is a home singleton. An exclusion per key is a grain per key. No feature brings a lease or a lock table of its own.

A holder cannot learn in time that it was replaced, so two activations can overlap while a silo is dying, and for as long as the cut lasts when it is [cut off from the database](cluster.md#a-silo-cut-off-from-the-database). Database effects are therefore conditioned on the stored row, and an effect outside the database is claimed there first or is safe to repeat. A workflow run's every commit is conditioned on its stored row. A plugin's connection lease is granted by the pool and ends when the instance's run ends. A flow step holds a turn of the flow's dialog grain, and what it writes after the turn or the flow ended is refused.

What a person sees of the replicas, their builds included, comes from the membership of the backend cluster through [the fleet reader](cluster.md#replica-status-and-alerting). Anything that must tell one process of a replica from the next keys on `ReplicaProcessIdentity.Local.ProcessId`.

### An object is a grain only when it holds something of its own

This rule decides whether an object of the domain that has a row in PostgreSQL, such as a device, a helper, an automation, a workflow or a run, is also a grain. A grain that is not the object itself but runs work in one place, or excludes a second run or holder for an object, such as the sync of a repository or the session of an adapter, follows [exclusive work is a grain](#exclusive-work-is-a-grain).

Such an object is a grain when at least one of these holds:

- Its newest truth is born in memory, and PostgreSQL follows it. The current state of a device and the value of a helper are the examples.
- Something about it must happen one at a time per key, and one conditional write in PostgreSQL cannot arbitrate it: the budget of a workflow, the steps of a run, the evaluation of a helper. The grain orders the calls; the state of a run and of a budget is still [decided in the run store](#a-grain-decides-nothing-about-a-runs-or-a-budgets-state).
- It holds a timer or a running process: a workflow run.

Otherwise it is a definition: a row in PostgreSQL, which a replica holds in memory where a hot path reads it ([configuration is read from the state in memory](#configuration-is-read-from-the-state-in-memory)), with a conditional write where something must hold once. An automation is a definition: its minimum interval and its schedule mark are conditional writes, the timer of its schedule belongs to [the one clock grain](automation.md#one-clock-grain-serves-every-schedule), and the part of it that lives is the run, which is a grain ([every fire takes the same steps](automation.md#every-fire-takes-the-same-steps)). A grain that would hold only copies of what lives elsewhere is a cache, and is judged by what each copy saves.

The same line decides how a run that something outside it wakes is found. A run that waits on a device property attaches to the holder of the value, [the device grain](cluster.md#waiting-runs), which answers with the value it holds. A run that waits on a helper attaches to [the helper grain](cluster.md#runs-waiting-on-a-helper), which asks it to check when the value changes; the wait index is read for it when a helper grain starts, when the replica of the clock grain starts and when the clock grain finds that the set of replicas changed. A run that waits on a trigger waits for something that happens, so it is looked up in the wait index when the trigger fires ([waking a parked run](cluster.md#waking-a-parked-run)). A `WaitTemplate` that reads helpers is one of the runs that wait on a helper. A sleep, a timeout and the recheck of an expression that reads the time are not found by anyone: the run grain wakes itself by a timer or a reminder.

### A replica that stops starts no further block

The workflow run grain asks `WorkflowRunEligibility` before each leaf, which answers no from `ApplicationStopping` on. A leaf that is running then finishes, and the activation moves to another silo ([the workflow run grain](cluster.md#the-workflow-run-grain)). The start of a run by a trigger does not ask: the run is stored, and its run grain runs it where it can.

### A request that stays open ends when the host stops

An endpoint that holds a request open until its client leaves (a WebSocket, a live stream) ends on `IHostApplicationLifetime.ApplicationStopping`, not on `RequestAborted` alone. Kestrel waits for open requests before any hosted service stops, so one that ignores the stop holds the whole shutdown timeout on every rollout. Send a WebSocket a going-away close first and cancel its loops afterwards. The loops such a request starts for its whole lifetime (receive, heartbeat, a push queue) start through `UnflowedStart`, so they carry nothing of the request that opened it. A bounded response such as a download is not ended early, and a body cut for any reason other than the client leaving aborts the connection. An action that changes the world outside the database, such as a device command or a scene, ends on neither token: once accepted it runs under its own 30 seconds through `AcceptedAction`. `ShutdownAwareRequest` in `Reeve.Api/Http` is the shared helper. It is internal to `Reeve.Api`, so an endpoint mapped from a plugin or library follows the rule only by being written to it.

### Postgres arbitrates ownership

What must happen at most once is decided by a conditional write in PostgreSQL, judged on the database's clock. Each use states its store and what it does when the store does not answer. The liveness of a replica is the membership of the backend cluster, whose table is in PostgreSQL too.

The budget of a workflow's run mode is decided in the workflow library's run store under a lock on the workflow's budget row.

The camera motion gate keeps the motion stretch and the pan-tilt-zoom quiet window of a camera in the memory of the camera's grain. It reports no motion while the backend cluster does not answer.

The app always runs as a cluster, with one replica or many: the Matter bridge's state messages run at every replica count, and no setting declares a single replica. The replica count a feature needs is read from the active silos of the backend cluster, never from configuration.

Rate limits are not shared. The named policies, the failed-login gate and the workload handshake limiter count in the memory of each replica. The workflow library's retention sweeps ask the host which replica runs them, and Reeve answers with a session lock (`IWorkflowLeaderGate`), because the library's default lets every replica sweep.

### A request to another replica goes through a port

A replica's report, its log lines, its stop, the Matter bridge's pairing actions and its resync, and whether it has clients of a hub, are asked or told through `IReplicaRequests`, which names one replica and answers `Answered`, `Gone` or `NoAnswer`. A caller treats `Gone` as "not a replica any more" and `NoAnswer` as "it may have done it".

### Every process has one replica id

Every process resolves one replica id (`REPLICA_ID`, then `Workflow:Engine:ReplicaId`) and refuses to start without it. No component generates a fallback, since plugins, the backend cluster and the workflow store must name the same replica. Each process needs an id of its own, and nothing detects two that share one. The database is PostgreSQL 18 or newer.

### Configuration writes are announced from the statements themselves

A write service saves and does nothing else. `ChangeInterceptor` watches the saves and the statements of
`ReeveDbContext`, `WorkflowDbContext` and `WorkloadsDbContext`, collects what a transaction wrote and publishes it
once it has committed. A rollback publishes nothing. A save or commit that failed or was cancelled publishes too,
because the database may have committed it.

`ChangeCatalogue` declares per entity what a write of it announces, and an entity without an entry announces nothing:

- **Configuration groups**, each with the properties that count for a modification. An added or deleted row counts for
  every group of the entity.
- **Change kinds** (`ChangeKind`), each with where its id comes from (the row's key, an owner's foreign key with its old
  and new value, the owner a row left, or no id) and which columns do not count, or which alone count.

Nothing reads SQL text to learn what it writes; each kind of write says it in its own way.

| Write | Source of what is announced |
|---|---|
| Tracked save | the change tracker |
| `ExecuteUpdate`, `ExecuteDelete`, also those of the libraries | the entity and the setters of the LINQ expression, which EF puts into the statement as a tag when it compiles the query. It names no ids |
| `Upsert` of FlexLabs.Upsert | the entity, declared by the command runner |
| Raw SQL | the call site |

- A raw write of something the catalogue announces runs inside `db.WritingAsync(…)`, which names the groups, the
  changes with their ids, or both. A declaration also adds to a bulk statement, and its changes replace the ones the
  statement gave for the same kind. A declaration holds for the commands the context runs during the call, and
  declarations do not nest. A declared command announces even when it changed no row.
- A write goes through one of the three contexts. A command on a connection of its own is not seen, nor is a change the
  database makes by itself other than through a foreign key.
- A delete also announces what its foreign keys change, as the EF model declares them: everything behind `Cascade`, and
  for `SetNull` what watches the key's property.
- A bulk statement that affected no row announces nothing.
- A bulk statement names the property it sets directly (`row => row.Name`, or `EF.Property` with a constant name) and
  runs over an entity, not over a projection. When the entity has an entry, any other shape of its setters throws when
  EF compiles the query, and a bulk statement over anything that is not an entity always throws.

After a commit `ChangeChannel` does this with what was collected:

- It sends the other replicas one message on the channel `changes`: the groups with the entities whose rows changed, and
  the changes by kind with their ids. A reader ignores the names it does not know. No message goes out for kinds that no
  replica follower takes when no group changed.
- Every replica, the writer included, runs its replica followers (`IReplicaChangeFollower`) and reloads the groups.
- The writer alone then runs the writer followers (`IWriterChangeFollower`).

A replica follower keeps something this replica holds in step, such as a cache, and also says what to do when messages
may have been lost. A writer follower does a thing once for the whole cluster, such as resetting grains. A follower that
throws is logged and not run again. A new follower states the kinds it takes and is registered as one of the two
interfaces. A new entity, or a column that somebody starts to follow, gets its entry in the catalogue in the same
change, and a group that [reads in parts](cluster.md#configuration-writes) names the entity in the part that reads it.

Every hard delete of a logical device goes through `LogicalDeviceRemoval.RemoveAsync`, which loads the attached helpers, so that their detachment is saved and announced beside the device.

### Configuration is read from the state in memory

Code reads configuration through `IConfigView<TState>`, or `IFeatureConfig<TConfig>` for feature configuration, and never queries the tables for it on a request path ([configuration writes](cluster.md#configuration-writes)). A write service calls `EnsureWritable()` right after its permission check. The trusted signing keys are the exception: every verification reads them from the table. The `Alerts`, `Deployments`, `Deliveries` and `Upkeep` groups serve periodic passes, which read them in place of the tables, and `Deployments` also the look-up of the deployed Matter bridge, a plugin's calls to its own workload, the fresh/stale label of a device and the wait for the adapters after a start. A pass that has no state does nothing, except the outbox sender, which claims rows while its group is not loaded.

- `Current` answers the state and throws `ConfigurationNotLoadedException`, answered as 503, while the replica has none. `TryGet` answers null instead. Background code uses `TryGet` and does nothing on null.
- A state is immutable and replaced as a whole. Two reads of a view can answer different states, so an action that needs one consistent state reads it once and passes the object on. States of different groups are not in step with each other.
- `Changed` is raised after another state was installed, the first one included, and not when a reload found equal rows. Its handlers only signal or swap a reference. Work that follows a change is a reaction registered with `AddConfigReaction`: it covers every key of the state, never only the changed ones, is safe to repeat and throws when it did not finish, so that it runs again.
- A component built from several states takes each once at the start of a build, runs one build at a time and builds again after `Changed` of any of them.
- A loader reads only the context it is given, so that a full load of a group comes from one database snapshot. After a reload of one part, its rows can be newer than the parts that were kept, until the next reload, so the code that builds a state tolerates a row whose partner is missing.

### A configuration write waits only for the replica that took it

A request that writes configuration is answered once its own replica has reloaded the groups it changed, or after 5 seconds. It does not wait for other replicas, nor for the work that follows the change (an instance start). No writer waits for the `Alerts`, `Deployments`, `Deliveries`, `Upkeep` and `References` groups, not even on its own replica: a write of an alert, a workload row or a notification returns once it has committed. No code may assume that every replica has the change when the answer is sent: a replica that misses the message keeps the earlier state until the sender reaches it again or leaves the cluster ([limits](cluster.md#configuration-writes)). What must hold across replicas at once is decided in the database, in the transaction that depends on it. A write a pooled plugin makes through a host call is a save like any other.

### The plugin registry follows the installation records

`PluginTypeView` alone registers and withdraws installed plugin types, and only from the installation records it has just read. It reads them from PostgreSQL, never from the loaded plugin configuration, so a change message can be lost without harm. A refresh loads no plugin code, downloads nothing and calls no pool. Refreshes, the removal of retired blocks and the withdrawal of a refused type's parts take `PluginTypeApplyGate`; nothing under it waits for a configuration load or for live runs.

### The commit of a plugin version

`stage.host.plugin-roll` keeps its id, its placement after the library's version commit with ordinal 0, its reversibility (irreversible once entered) and its failing `Down`. Its `Up` commits the open operation's candidate: the installation record, the grant, the consent and the commit time, in one transaction. It may run again after it succeeded, and waits for no replica. A commit that fails throws, so the library asks the stage again; when no open operation owns the update it returns `Failed` instead, because asking again would never succeed. The library journals an update by stage id and reads that journal on whichever build leads next, so a build that does not register the id an update stands at cannot continue it.

Installed state changes only in a commit: nothing writes the grant or its consent for a version that is not installed yet, and every other writer of them is refused while an install or update of the type is open and not committed.

### The worker thread pool has a floor of sixteen threads

At start-up the backend raises the .NET worker pool minimum to `ThreadPool:MinWorkerThreads` (default 16, valid 1 to 1024) and keeps a higher minimum the runtime already chose. An out-of-range value refuses the start. The runtime sizes the floor from the CPU limit, one thread on a one-CPU pod, and adds threads only slowly. A few blocking waits at once would otherwise stall all other work while the CPU idles.

### A start that cannot finish ends the process

A backend that cannot start writes one line, `[start] <type>: <message>`, and exits with code 75; the container runtime starts it again. No failure is counted or stored, no part of the backend is left out to get it running, and no unguarded or partial path stands in for a step that failed. A new start step throws, with a message that says what the operator can do. A fault after the start ends the process with 75 too, and only a requested stop exits with 0.

- The Postgres wait (`Database:StartupWaitSeconds`) runs before the host is built. It retries only transient failures (a refused, reset or timed-out connection, SQLSTATE class `08`, `57P01`-`57P03`, `53300`). A wrong password or a TLS failure ends it at once. The operator commands do not wait.
- The migration lock is waited for without a limit. Its holder either finishes or dies, and PostgreSQL drops the session of a dead one ([advisory locks](cluster.md#advisory-locks)).
- The host's start, with the cluster join and every hosted service, is bounded by `Hosting:StartupTimeoutSeconds` (default 300, range 30 to 3600). Hosted services start one at a time.
- The chart's `startupProbe` covers the Postgres wait, the migrations and the other steps before the host starts, and that timeout. The chart refuses a `backend.postgresStartupWaitSeconds` that does not fit.

### Readiness says that the replica has started

`/health/live` answers as long as the process answers. `/health/ready` is healthy once the host has started, which includes an active silo, until it begins to stop. It does not cover a configuration group that cannot be loaded, which the alert `configuration.not_loaded` reports. PostgreSQL and the read replica are degraded-tagged: they appear in `/health/details` but never pull a replica out of rotation, because an outage of a shared dependency would take out all of them at once. Alert on the details endpoint, not on readiness.

### Transport and proxies

Nothing in a deployment may depend on which replica a client reaches.

#### Transport identity is per replica, and nothing may depend on affinity

Every hub client opens its WebSocket without a negotiate call, so any replica can take the connection and the cluster bus carries messages to the one that holds it. Nothing requires session affinity at the load balancer. Route messages by deserialised type, not per channel. Every broker client id is replica-unique, because the broker disconnects the older of two connections sharing one. Anything that depends on a retained snapshot stays broadcast, and a correlated request/response stream is never sharded.

#### Proxies resend only a 503 and read for at least 120 s

A balancer or proxy in front of the backend resends a request only when the connection failed before the request was sent, or, for an idempotent method, after a connection error or a `503`. It never resends after a read timeout, because a request that timed out may have committed. Its read timeout on `/api` is at least 120 s, otherwise a long request is cut off although it completes. The grace period (60 s in the chart, 55 s in Compose) is longer than `Hosting:ShutdownTimeoutSeconds` (default 45, range 5 to 600), so a request that outlives the shutdown timeout is cut off. The chart's render guard checks that the grace period covers the timeout and the preStop sleep, and `deploy/scripts/balancer-retry-check.sh` checks the shipped `deploy/balancer/nginx.conf` when run by hand.

#### A replica keeps no plugin files

What every replica needs of an installed plugin is in the database and in object storage. A replica unpacks a build into a private directory below the system's temporary directory, and may lose it at any time. No other process reads or writes that directory, and nothing decides what is installed by looking at a disk.

## Upgrades

### A schema change needs every replica stopped

A build that has to migrate does not start beside a running backend: the [start check](cluster.md#the-start-check) waits 2 minutes for the others to stop, then refuses and names them. A migration may therefore drop, rename or tighten what the build before it reads, build an index on a large table or rewrite one, in the release that needs it.

A migration never builds an index `CONCURRENTLY`, because a concurrent build waits on every open transaction, that of a replica waiting for the migration lock included.

An older build does not start on the migrated database. `Down` is not a way back for an operator: going back over a migration is a restore ([upgrading](../operations/upgrading.md)).

### A message between replicas stays additive

A release without a migration may replace the replicas one at a time, so two builds share the database and the cluster for as long as that takes. What one replica sends another, or leaves for another to read, therefore changes only by addition: a grain interface and its serialized types, a request to a replica and its answer, a bus or hub message, a value stored in a column.

- Additive is an optional field, a new message that a build without it can ignore. It ships as is.
- Anything else ships in a release with a migration, an empty one if the release has no other. The migration makes the start check stop the older build first. That covers a changed key formula, a new value an older build misreads, the timings of the backend silo, the grain directory, and a library or Orleans package whose notes do not say that two versions may meet.

The reasons are concrete: an older replica that loads a dropped column fails to load that configuration group and keeps its last state, and a key formula or channel name that differs between builds lets two builds win one event or hear none.

The adapter frame targets `plugin.adapter.discovered`, `plugin.adapter.state` and `plugin.adapter.data-frame` reach a pooled instance through its grain.

### A frozen name is renamed only by a release with a migration

These are shared between replicas by name and are never renamed or reshaped in a release that may roll:

- the names of session locks
- grain aliases, and the requests and answers of `IReplicaRequests`
- bus channels, hub types and method names
- the members of a replica's report, the entry fields of its `poolClientFaults` (`poolId`, `kind`, `sinceUtc`, `gateways`, `reason`, `expectedBuild`, `actualBuild`) and the numbers of `PoolClientFaultKind` (`NoGateway` 0, `GatewayUnreachable` 1, `BuildMismatch` 2, `MembershipUnreadable` 3, `ClientNotCreated` 4, `CertificateRefused` 5; a reader that meets another number words it generically), the process-identity keys and the Data Protection purposes

The kind `BuildMismatch` (2) means that the client of the pool is connected and the pool runs a build other than the
replica's for more than 10 minutes.

A renamed grain runs twice, a renamed lock excludes nothing, and a renamed hub type splits the live updates. Nothing
compares the names automatically.

### Releases and libraries

The SemVer core of a host build is `<Version>` in `backend/Directory.Build.props`. A release build takes its version from the tag without the `v`, and the release commit raises the core. A hotfix release is cut from `main`, never from an older tag. A deployment names one released chart version from OCI, which fixes the chart and every image.

## Testing conventions

- Integration tests run against real PostgreSQL/TimescaleDB in containers. Never use SQLite or an in-memory provider for persistence or sessions there. A change to entity shape, mapping or keys runs against the integration tier.
- A test asserts behaviour (a call returns, refuses, routes or converges), not a version pin, a naming convention or a constant's literal. A test that asserts a refusal pins the specific failure (error code or exception type), not just "it failed".
- Unit tests use fake time (`FakeTimeProvider`, `vi.useFakeTimers`) or await a signal, never a fixed sleep.
- Tests do not hard-code `/tmp`. Use a per-test temporary directory.
- A latency or throughput bound carries `[PerformanceFact]` and runs only with `REEVE_RUN_PERFORMANCE_TESTS=1`.
- End-to-end specs run serially against a reset database and an injectable clock, serve a built bundle and run without retries. See [end-to-end testing](../development/e2e-testing.md).

## Security

### Permission codes are a closed core contract enforced in the service

Authorization is checked against string codes in `backend/src/Reeve.Domain/Permissions/PermissionCodes.cs`. A new code means editing the catalogue and its `All` collection, seeding a row and, if a controller names it in a policy attribute, registering the policy (an unregistered policy name answers 500 instead of 403). A code describes a platform capability and is never named after one plugin's protocol. The authoritative check is an imperative permission assertion inside the service, so a background runner or a second controller cannot reach the operation ungated. Policy attributes are defence in depth, and anonymous endpoints are a closed, deliberate set. A denial names the missing code in the server log and never in the response body.

### Access is filtered in SQL, and an inaccessible resource is not found

Every read path over device- or scene-scoped data applies the accessible filter as a SQL predicate before counting and paging, because filtering in memory gives wrong totals and empty pages. A resource the caller cannot reach answers not-found, not forbidden, so no endpoint is an existence oracle. Sources inherit access from their logical device. One evaluator is shared by the domain check, the database-side filter and the point check, so list, detail and command cannot disagree.

### A token can never exceed its owner

A personal access token's effective permissions are the intersection of a capability ceiling, the token's own scope and the owner's current permissions, computed once and never widened elsewhere. The ceiling (`PatCapabilityCeiling`) is a source constant in `Reeve.Domain` and must never read configuration. Interactive-only surfaces refuse any inbound bearer before the permission check.

### Sessions are server-side records behind an opaque cookie

Sign-in creates a server-side session record and an opaque `HttpOnly`, `SameSite` cookie, secure over HTTPS. There is no refresh endpoint and no client-held bearer token, so sign-out and password change revoke immediately by deleting the record. The record is a row in PostgreSQL keyed by the SHA-256 of the cookie value, and it never holds permissions. A replica may answer from a copy at most 30 seconds old, or 15 minutes while the database does not answer, and drops it on the revocation hint. A session that cannot be read is answered 503, never 401. A token signing key and an initial administrator password must be supplied before first start. The backend checks the signing keys for presence and a length of 32 characters and the administrator password for presence only; no example values ship. The bootstrap credential is flagged must-change and issues a single-purpose change token instead of a session.

Every new session, PAT or user-status revocation path publishes the hub-revocation cluster hint after its durable change. Each hub connection and live camera stream records its credential and user in a replica-local index, and periodic revalidation is the backstop for lost hints.

### Every outbound client is guarded

Register every new outbound HTTP client with the shared guarded handler, or it opts out of every egress control. The guard rejects non-HTTP schemes and embedded credentials and refuses loopback, link-local, metadata, carrier-grade-NAT and private ranges at TCP connect time, after DNS resolution, which defeats DNS rebinding. The inner handler never follows redirects, and the safe wrapper follows GET redirects only and re-checks the allowlist at every hop. The handler keeps no cookie jar, so a `Set-Cookie` is never replayed. Every refusal is written to the operator-visible block log with host, port and reason. A plugin's OAuth code exchange uses the plugin's own egress chain and grant.

The exception is the client a pool process downloads its Python with (`PythonRuntime`). It follows redirects, because GitHub redirects a release file to another host, and it reaches private addresses, because a mirror is usually on the local network. It starts only at `github.com` or at the address an administrator set for the pool, never one a plugin names, and checks the archive against the SHA-256 in the list from the same source.

### Outbound TLS clients do not resume sessions

The backend (`Reeve.Api.csproj`) and the pool process (`Reeve.PluginHost.csproj`) both set `System.Net.Security.DisableTlsResume`, so no TLS client in either process resumes a session. Every client the host builds that validates the peer's certificate also builds its `SslClientAuthenticationOptions` through `WithoutSessionResumption()`. A resumed session would hand the validation a cached certificate, and a server that reloads a short-lived leaf would be refused with `NotTimeValid` once the cached one expires.

### Scripting is unsandboxed and the permission is the control

The workflow scripting block runs user code with full privileges of the process that runs it. The host ships no script block: the plugin type `csharp-script` registers the block id `CSharpScript` and runs scripts in its pool, where a script's calls to the script host targets act as the workflow owner and the script otherwise holds whatever the pool process holds. The block needs a dedicated permission held by administrators alone, checked at author time and again at execution against the workflow owner, and the id counts as privileged whether or not a plugin has registered it. Sandboxing inside a process is not achievable, so treat that permission as equivalent to deploy access to the process that runs the script and never feed untrusted input into a script. `Managed:Capabilities:CSharpScripting` turns the block off and refuses the plugin's registration of the id. The registry gives the id only to a privileged block of the plugin type `csharp-script`, compared exactly, and a host block that claims it stops the start. A workflow that holds the block does not start until the plugin has registered it. Any other user-authored expression surface (the tariff formula, for example) gets a hand-written parser, never a script host.

### Sign-in rules

- A passkey is never the only way in. The rule that every account keeps a way in counts passwords and live provider links only, because a passkey is bound to one handset. A sensitive ceremony needs a purpose-bound step-up token, plus the current password when the account has one.
- Failed password sign-ins are counted by source address, never on the account, because an account lock lets anyone lock anyone out. Wrong authenticator codes are the one count kept on the account, and backup codes and passkeys are never refused by it. The address is `HttpContext.Connection.RemoteIpAddress` after the forwarded-headers middleware, never a header or body field. A forwarded-header trust-list entry that does not parse fails the boot.
- An operation that changes what an account can do or how it signs in writes its audit row in the same save. Audit metadata and logs never carry a plaintext secret: no challenge tokens, raw credential ids, session ids, setup passcodes, pairing codes or private keys. A line that must correlate a session across replicas carries a short non-reversible fingerprint.
- Write roles through `User.AssignRole` and `User.ReplaceRoles` and status through `User.SetStatus`. The entity refuses to take the built-in administrator out of Active or give it a role set without Administrator, and `BuiltInAdministratorGuardInterceptor` enforces this at save (409 with `built_in_administrator`, and 403 for deleting the Administrator role). Writes that skip the change tracker (`ExecuteUpdate`, `ExecuteDelete`, raw SQL) bypass it, so do not use them on user, role and user-role tables.

### Responses and headers

- Only GET and HEAD responses of host controller actions outside `/api/auth` are compressed. A GET whose body can hold a secret (a token, a key, a pairing code, a raw configuration document, echoed request data, log or plugin-authored text) carries `[NoResponseCompression]`, because compression leaks such a body through its length (BREACH). A reverse proxy in front of the API adds no compression.
- Every backend response carries content-type-options, frame-options, referrer-policy, permissions-policy and a strict content-security policy, plus transport security in production. The static front end repeats them on the files it serves and adds none to a response it proxies. In the front-end nginx configuration a header directive is not inherited into a location block that declares any header of its own, so repeat every header in each such block. CORS origins are enumerated per environment, and credentials are enabled only with explicit origins.
- API errors are RFC 7807 problem documents carrying the request path and a trace identifier. Destructive administration refuses with 409 and a machine-readable code (deleting yourself, deleting or demoting the last active administrator, deleting a role still in use).

### The server decides whether a privileged update needs fresh consent

Whether a workload update escalates anything is computed server-side by comparing the recorded consented profile with one derived from the release manifest and the resubmitted parameters. The check fails closed on a fresh install, a missing profile, an added workload or any derivation error. Approving a privileged deployment, changing provider settings, force-adoption, revealing or rotating a workload token, and any parameter edit that widens a resolved host or device path all require the dedicated approve permission, which is close to node-root authority and is not implied by ordinary integration management. Every escalating mutation and live-credential return fails closed on a missing context, an unresolved principal or a thrown check.

## Backend API and clients

### OpenAPI

Every type reachable from a published route takes its OpenAPI schema id from its short name alone. Two published types with the same short name must not coexist: rename the one this repository owns. One collision aborts generation of the whole document, so `/swagger/reeve/swagger.json` answers 500 for every endpoint.

Request contracts are positional records with their DataAnnotations bounds on the constructor parameter, which MVC reads and Swashbuckle does not. `RecordParameterValidationSchemaFilter` copies them onto the schemas. `SwaggerCliStartup` registers what `ApiRegistration` registers for the document and must not drift from it. An endpoint moved to a minimal-API route keeps its URL and gets its refusals reattached by the host, because minimal APIs run no DataAnnotations.

### Frontend contract mirrors are generated

Every frontend zod schema that mirrors a C# contract is generated by `backend/contracts-codegen` into `frontend/src/contracts/generated/`. A contract change regenerates the mirrors in the same commit, and no generated file is edited by hand. A tolerance (an optional or defaulted member, a loose enum) is a per-member override with its reason in the area file under `backend/contracts-codegen/Areas/`. A hand-written schema exists only where the frontend deliberately narrows a generated one, and it extends the generated schema. The `contracts-codegen` CI job fails when a committed generated file differs from a fresh run.

The backend writes a nullable member as `null`, never omitted, unless it carries an ignore-when-null attribute. The client mirror accepts the literal `null`, and the generator derives this from the C# member.

### Web and mobile client rules

- All web API traffic goes through the shared HTTP instance, and responses are parsed through schema validation. On mobile, every call and the realtime hub connection use one shared cookie-carrying client, because a second client has its own cookie jar and fails every call as unauthorized. Session material is held in memory or platform secure storage, never in plain text.
- One teardown function clears the query cache, the view-mode cache and store, the dashboard draft and the editor canvas. It runs on sign-out, on any session-ending 401, on a failed bootstrap and on an identity swap. Any new session-scoped singleton or client cache that can name a device or a person joins it. An endpoint answering 401 about a credential inside an authenticated session is flagged as a credential re-check, so it does not sign the user out mid-dialog.
- A value domain, unit spelling, failure message, availability verdict or capability ordering has exactly one implementation, imported by every consumer. The exception is the default order of the readings on a tile, which may differ between screens. The household's chosen readings apply on every screen that draws a tile.
- View mode is UX only. No authorization decision keys off it, and no client gates an affordance on a role name, since roles are renameable data. Gate on permission codes.
- A live state push patches the existing collection item in place. On reconnect, invalidate the cached device-detail entries and refetch a device list at most once, at a random moment within a few seconds. Missed pushes are not replayed, and refetching per device or all at once is a thundering herd on a large inventory.
- The frontend image serves nothing outside `/assets/` as `immutable` or with a positive `max-age`. `Cache-Control` is written once, in `frontend/nginx.conf`. `frontend/public/sw.js` keeps the `__BUILD_ID__` placeholder in its cache name, which the build replaces with a hash of the emitted files.
- In `frontend/nginx.conf` and `deploy/balancer/nginx.conf`, every `proxy_pass` names an `upstream` (or an address literal), every named upstream server carries `resolve`, a lone server also carries `max_fails=0`, and the file declares a `resolver`. Otherwise nginx resolves a name once at start and a recreated backend answers 502 until nginx restarts.
- The production frontend build, not a bare no-emit type check, is what proves the tree compiles.

### Reachability is read from availability, not from the freshness label

A consumer decides whether a device is reachable from the `availability` field, plus the `silent` flag for a sensor, a presence reporter, or a smoke, carbon monoxide or gas detector with its own window. The freshness label is display only and is not an outage signal, and no client ages a reading itself: the server pushes the flag when it changes. A device that reports on change is quiet when nothing happens.

### Mobile

The mobile app is a read-oriented companion, split into a framework-free core and a thin platform head.

#### The mobile core carries no UI framework, and the head is proved on a device

The mobile core holds every view model, service and projection and references no UI framework assembly. The platform head holds markup and platform services only. Markup and platform defects compile clean and pass the machine suite, so run a mobile change on a device or emulator from a build that compiles its markup. Manifest attribute values and permission strings are verified on a real image.

#### Mobile is read-oriented, and critical actuation is confirmed

The phone monitors the house and sends simple commands. What it may change is a closed list: friendly name, favourites, room, scene activation, per-capability actuation and pairing. Complex authoring stays in the web client. Every actuation of a capability an administrator marked critical goes through the single confirm gate and shows a visible confirmation. The armed confirm stores the capability key and value, and the second tap dispatches the stored value. The critical flag is server-side data, never a name heuristic.
