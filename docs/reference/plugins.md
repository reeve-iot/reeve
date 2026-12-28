# Plugins

A plugin is a **driver**. It owns bidirectional translation between one vendor protocol and Reeve's
canonical device vocabulary, and it is the only place vendor vocabulary is allowed to live. No layer
above a plugin parses vendor keys or coerces wire values.

- Write one: [plugin authoring guide](../development/plugin-authoring.md)
- Publish and install one: [plugin distribution](plugin-distribution.md)
- What ships today: [integrations](integrations.md)

## A plugin runs with full trust

A plugin comes in one of two forms:

- A **.NET plugin** is an assembly in a collectible assembly load context in a pool process.
- A **native plugin** is a Linux program in Rust, C, another compiled language or Python, in a process of its own beside
  the pool process. A crash ends that process only ([a native plugin runs in a process of its
  own](../architecture/plugins.md#a-native-plugin-runs-in-a-process-of-its-own)).

Both offer the same: devices, workflow blocks, alert subscribers, configuration flows, cameras and views. Two things
differ for a native plugin. It cannot deploy workloads, so it has no sidecar, and it is published to an OCI registry only.

Either form runs with the full trust of the pool's operating-system user and no sandbox around it, so it may use
arbitrary libraries, native SDKs and raw sockets. The permission
model is consent, least privilege and an audit trail, not containment. A .NET plugin can reach past its grants by
reflection, and either form bypasses the egress proxy entirely by constructing its own client or opening a raw socket.

Install a plugin only from a publisher you would trust to run any program on the host.
Installation is not a security boundary, and the sidecar/companion split is not one either — that
split is about hardware coupling and replication. Network-level controls (cluster network policy, an
egress firewall) are the only real containment for a plugin, and they need a network plugin
that actually implements network policy.

## What a plugin may reference

This section is about .NET plugins. A native plugin links `libreeve.so.1`, which the pool provides, and any library it
ships in its build; the SDK describes [its interface](https://github.com/reeve-iot/reeve-sdk/blob/main/native/README.md).

| May reference | Must never reference |
|---|---|
| The plugin abstractions package | The application, infrastructure or domain assemblies |
| The contracts package | Another plugin |
| The plugin-authoring helper package | The product source tree (contracts come from the NuGet packages only) |
| The shared sidecar wire-protocol contracts (client plugins only) | |
| Any other NuGet package | |

No non-plugin project references a plugin. The authoring helper package is a convenience layer
(vendor-to-canonical value maps, unit converters, typed device builders) and never a trust or
enforcement boundary — referencing it grants no capability.

Only the assemblies named in `HostSharedAssemblies.txt` of the SDK's `Reeve.PluginPackaging` package (the one list the pool's load context, `reeve-plugindev` and the `Reeve.PluginAbstractions` build targets all read) are shared
with a plugin's load context: `Reeve.PluginAbstractions`, `ReeveWorkflow.Abstractions`, `Reeve.Contracts`,
`Reeve.Adapters.Protocol` and `Microsoft.Extensions.Logging.Abstractions`. Anything else a plugin ships loads
isolated in the plugin's own context, and if that type also appears on the shared host facade, the identity split
throws a missing-method error the first time the plugin touches it.

`reeve-plugindev` allows a build to rely on an assembly it does not ship only when the plugin host provides it (the runtime does not enforce this; it is the tool's check): the assemblies the plugin host
shares with plugins (the host-shared list and the assemblies those reference) and the shared frameworks. `reeve-plugindev declare` and `pack` (and
`validate`, as `declaration_failed`) refuse a build that references any other assembly statically and does not ship it,
and name the assembly.

A plugin must not reference a newer version of a shared assembly than the host provides. `reeve-plugindev validate`
refuses it (`preflight_assembly_missing`), so a plugin built against a newer SDK package needs a Reeve that provides it. The tool
also refuses a plugin that uses a type of a shared assembly the host does not provide, such as a contract a later
release removed (`preflight_host_type_missing`, naming each type); a pool runs the type check when it describes the
build. A manifest's `minSdkVersion` states the lowest Reeve SDK the plugin accepts, and the host refuses to install or
load it when the SDK it provides is older, or of another major; see
[version compatibility](plugin-distribution.md#version-compatibility).

## Lifecycle

Each configured instance is a row in the database. Several instances of one plugin type, backed by one artifact,
run concurrently.

| Phase | What the host does | What the plugin must do |
|---|---|---|
| Create | Calls the factory with the instance id, the persisted configuration and the host facade | Read configuration defensively; never throw for a missing optional value |
| Start | Calls `StartAsync` once, with a token that a restart, a stop or the host stopping cancels | Open connections, take a connection-ownership lease, start background work, and observe that token |
| Run | Routes commands and health checks | Serve; report health honestly |
| Health | Polls for a health report | Return healthy, degraded, unhealthy, not-configured or unknown |
| Stop | Calls `StopAsync` | Close connections, cancel work, release leases |
| Dispose | Disposes after stop | Release sockets and native handles |

After stop and dispose the host removes the instance's unclosed state-feed subscriptions, disposes its tracked MQTT
connections and retires its workload ingestion sink. A later start builds fresh resources.

A plugin that throws during start is marked **faulted** and the rest of the application continues. Faulted is set by
the host and tells a crash from "not started yet", so a plugin never returns it from a health report. Dispose sockets
and native handles in the load context's unloading handler: a static reference blocks unload, and an unload can
otherwise orphan a connection.

A native plugin has the same lifecycle. The host calls the functions `create`, `start`, `stop` and `destroy` of its
program ([the life of an instance](https://github.com/reeve-iot/reeve-sdk/blob/main/native/README.md#the-life-of-an-instance)). All its instances share one process, and when that process ends by itself each of them fails with the
exit code or the signal in its health and is started again with a growing delay.

### Load contexts of .NET plugins

A .NET plugin runs in a collectible assembly load context of the pool process, one for each instance. The pool
retires the context when its instance ends: it unloads the context and releases `System.Text.Json`'s type caches
([the constraint](../architecture/constraints.md#a-pool-retires-a-load-context-it-never-only-unloads-it)). A plugin
whose own static field reaches its factory or registration (a singleton `Instance`, for example) keeps its old context
until the pool process ends, which costs one context per reload of such a plugin.

### Instance operations

An instance runs in its pool, which runs one lifecycle step of it at a time, and the pool's supervisor decides which
step is next ([who drives the supervisor](../architecture/plugins.md#who-drives-the-supervisor)). Different instances
run in parallel, so a slow `StartAsync` delays only the next step of its own instance.

- Each lifecycle call is bounded at 30 seconds. An overrun start faults the instance with the reason.
- A failed start is retried by the supervisor with back-off. An operator's start or reload ends the back-off.
- A reload stops the running copy and starts the installed build. An instance that is not running answers 409.
- Lifecycle calls run outside the request that asked for them, so plugin code in `StartAsync` sees no caller principal and
  no personal-access-token scope.

### Instances and grants follow the stored rows

An operator's write reaches every replica as a change of the plugin configuration. A
request that creates, enables or edits an instance, or changes its permissions, writes the row. Every serving replica
sends the pool the set of instances the configuration holds, each with its configuration revision and the fingerprint of its
grants, and the supervisor starts, reloads or stops what differs.

- The Plugins page refetches its instance list every couple of seconds while an instance is enabled but neither running nor
  failed, for about 30 seconds.
- Every start asks the adapter for a snapshot, because frames that reach an instance while it is stopped are dropped.
  The request is best-effort, and only the replica that holds the adapter's socket sends the close.
- Work that fails or is refused is retried after 1, 5 and 15 seconds and then every 60 seconds, until a pass finds
  everything agreeing or a newer configuration supersedes it.
- An enabled instance that no pool can run reads `Faulted` with the reason on every replica: its type is not loaded or not
  assigned to a pool, its type id is reserved, or its build needs another backend.

## The host facade

The root facade exposes only baseline members plus the granted permission set, the granted device
types, and a `TryGet<T>()` lookup. **Every gated capability is a sub-interface fetched from a bag and
simply absent when its code is not granted.** A plugin checks for a capability and degrades; it never
catches an exception to discover a denial.

The root facade surfaces no service provider, no scope factory, no raw data-protection provider and
no raw HTTP client factory. Each would give a plugin an ungated path or a way in by reflection.

Baseline capabilities need no declaration and are each instance-bound:

| Baseline capability | Binding |
|---|---|
| Logger | Instance-scoped |
| Audit sink | Records each action as `plugin/<typeId>/<action>`, cut to 100 characters, with the plugin type, instance and the action as given in its metadata; drops a plugin-supplied actor id |
| Own-device event sink | A plugin always reads, reports and controls the devices it owns, regardless of any device-type grant |
| In-memory cache | A private instance, never the host singleton |
| Issue registry | Surfaces repairable problems to the operator |
| Data protector | Pre-derived under a purpose the plugin cannot rebase |
| Replica id | |
| Connection-ownership lease | Needs no grant, so every plugin can avoid a second connection to one device |

The services a plugin sees are scoped to it:

- The distributed cache is a per-instance view of the table `integration.plugin_cache_entries`. Every entry expires within
  30 days, and an entry without a TTL gets 30 days. Deleting an instance deletes its entries. All of them are gone
  after a database crash or a failover. A key is at most about
  2 500 bytes long, and PostgreSQL refuses a key or a value that contains a NUL character. Values are stored as the
  plugin gives them, without encryption, and are part of a database backup.
- A plugin type id longer than 93 characters has no settings namespace. The `settings` facade refuses every read and
  write for it.
- The audit sink drops any actor the plugin sets and records every action as `plugin/<typeId>/<action>`, so a plugin
  cannot forge a first-party audit entry.
- The plugin diagnostics payload redacts sensitive config fields for every caller, and replaces string values that look
  like internal URLs. Plugin-contributed diagnostics run under a timeout and a 1 MB cap and return an error envelope
  when they exceed either.
- The seeded instance of the platform-owned `system` plugin is hidden from listings and answers 404 from every instance endpoint.

## Workflow blocks

A plugin block is an action block: input and output ports, a configuration schema and one execution from inputs
to outputs with the grant-built facade as `context.HostServices`. Its `context.Services` resolves nothing and its
expression evaluator throws. A block that declares sub-canvases
(`SubCanvasNames`, `OnlyDrivesItsSubCanvases`), declared outputs (`SupportsDeclaredOutputs`,
`DeclaredOutputsCollect`), generic ports (`TypeParameters`), dynamic ports (`HasDynamicPorts`) outside a plugin, ports resolved elsewhere
(`PortsAreResolvedElsewhere`, `RunsWorkflowFrom`), suspension (`CanSuspend`) or an `Expression<T>` or scope-variable
port is refused on its own: the plugin installs and its other blocks and types load, and the replica logs the refused
block with every rule it breaks. A plugin's block may declare
dynamic ports: the node's `InputPorts` and `OutputPorts` configuration lists them with their types, and the pool reads
each input by the type the backend sends with it. `IsIdempotent` and `IsPrivileged` are allowed. The id `CSharpScript`
is reserved for the C# script block, which the host does not ship: only a privileged block of the plugin type
`csharp-script` may register it, while C# scripting is on, and it reaches the backend as the run's owner through
`IScriptHostServices` when its grant holds `workflows.script-host`. See
[plugin authoring](../development/plugin-authoring.md#workflow-blocks-are-actions).

## Permissions

A manifest declares permission `codes` (each optionally `required`), `deviceTypes` and `hosts`. The
operator grants a subset. Enforcement reads **granted** only, and the
factory re-clamps granted to the intersection with requested at build time, so a stale or tampered
grant wires nothing extra.

- Codes match **case-sensitively** against a closed list. An unknown code fails the manifest parse, and a code from the
  human role namespace is unknown here.
- **A grant is keyed on (repository, plugin type), not on the instance.** Consent is captured once
  per type at first setup; a second instance must not re-ask and must not clobber the grant. An
  in-place update reuses the existing instance row and preserves its enabled state.
- If the host cannot resolve a plugin's grant at start, the plugin runs with an empty
  grant, so every permission check refuses. The next change of a grant resolves the grant and reloads the
  plugin; a config or repair flow resolves it again on its next attempt.
- A grant change never applies mid-call. Once it commits, every replica reloads the plugin configuration.
  The pool reloads the instances of the type and each replica rebuilds its plugin alert subscribers. An
  unchanged grant reloads nothing. A subscriber rebuild loses the state the subscriber holds in fields, as a reload does.
- An existing installation does not gain a newly-requested permission on upgrade. The new code
  path stays denied until the operator re-grants, so a missing capability must degrade to an
  actionable unhealthy state rather than throw.
- A `hosts` entry `config:{key}:{mode}` is a config host token: granted per type like any host, resolved per
  running instance against that instance's config field `{key}` ([config host tokens](#config-host-tokens)).
- There is no MQTT code: a manifest that requests `mqtt.outbound` is refused at install as unknown. A release
  installed before the code was removed still loads, and the code in its manifest and stored grant wires nothing.
  An MQTT plugin opens its own connection to the broker the owner types.
- Empty `hosts` means deny-all outbound HTTP over the vended client. Empty `deviceTypes` means **all**
  device types.

### Outbound HTTP

The egress guard covers only the vended HTTP facade. A raw socket or a self-constructed client is
ungated no matter what the manifest declares — device I/O over a raw socket needs no permission, and
the host allowlist governs HTTP alone.

Every resolved address is checked at connect, for the vended HTTP client; raw sockets, an MQTT plugin's broker
connection included, are not covered. An address literal such as `[::1%251]` is judged by its address, zone
or not, without a DNS lookup. A granted host may resolve to a
private LAN address (RFC 1918, `fc00::/7`) with no opt-in, and the Reeve host's own pod, node and in-cluster
Service addresses are LAN addresses.
Loopback, link-local, carrier-grade NAT, multicast and the unspecified addresses are always refused; the
operator's host lists do not open them, only an exact `IpAddress` entry of the operator allowlist does. With
`Plugins:Egress:LanOnlyThroughOwnerAddresses` on, a LAN address is reached only through a grant of `"*"`,
an address the owner typed, a host on the operator's private-host list or a listed address
([network egress](../architecture/security/network-egress.md#plugin-egress-to-the-lan)). The operator allowlist is the enabled database rows, editable at runtime with no restart, or the
`Managed:Egress` section when the deployment declares it; every block is written to a blocked-egress log the operator can read.

Each replica checks against the allowlist it holds in memory and replaces it when the rows change. Until the first load a
guarded call is refused and never wrongly allowed. A load that fails is repeated and leaves the list in memory as it is.

The operator's `Host` and `PrivateHost` entries never widen a plugin's grant: a plugin reaches only the hosts
its grant admits, and a new source is a manifest host and a new grant, not a row in the operator allowlist.

Every call through the vended client is summarised into the plugin call log: method, host, path, status, duration. A
plugin in a pool has no entry in that log, whichever pool: its pool process writes one line per request to the binding's
log (the instance's or the scope's), and each ends with "(reported by the plugin process)". Bodies, headers and the
query are never captured, and neither is the path's text, which may hold a credential: the log carries the route template the plugin set for the request, or
a per-process keyed fingerprint of the path. A denial lands on the egress dashboard, attributed to the plugin type and,
for an instance, the instance (a type scope and the other subjects that are no plugin instance carry the plugin type
only), and raises an `egress.denied` alert for that subject, host and port that the subject's next allowed call to them
clears (for a pooled plugin, its next successful connect through the proxy). It raises no plugin issue.

### Config host tokens

A manifest `hosts` entry `config:{key}:{mode}` means "the host the owner typed into the config field named `{key}`".
The grant holds the token per plugin type, like any other host, and each running instance resolves it against its own
config, so two instances of one type reach only their own addresses. The author's side is in the
[authoring guide](../development/plugin-authoring.md#hosts-the-owner-types-config-tokens).

The `config:` prefix and the mode are lowercase. `{key}` is one or more ASCII letters, digits, `_`, `-` or `.`. Any
other entry that starts with `config:`, in any case, is refused as `invalid_manifest`. `"*"` may not be mixed with a
token.

| Mode | Accepted value | Allowed |
|---|---|---|
| `url` | an absolute URL with a host: `http://192.0.2.20:8899/onvif`, `mqtts://broker.local`, `rtsp://[fd00::20]:554/` | that host, on the port the URL names; without one, the scheme's default (`http` and `ws` 80, `https` and `wss` 443, `mqtt` 1883, `mqtts` 8883). Any other scheme needs an explicit port |
| `host` | a host name or IP literal with an optional port: `camera.local`, `192.0.2.20:8899`, `fd00::20`, `[fd00::20]:8080` | that host; with a port only that port, otherwise any port |

The value is trimmed, and only the host and port of a URL are kept. A host name is lowercased and converted to ASCII.
An IPv4 address is accepted only as four decimal numbers from 0 to 255 without leading zeros, an IPv6 address is kept
in canonical form, and an IPv4-mapped one counts as the IPv4 address it carries. Refused values are a URL without a
host, a URL of an unlisted scheme without a port, a port outside 1 to 65535, a wildcard, an IPv6 zone index, any other
spelling of an IPv4 address (`127.1`, `0x7f.1`, `3221226004`) and, in `host` mode, a scheme, path or `@`.

**Install check.** The field must be exactly one field of type Text or Password in the plugin's instance config schema
(a factory's `ConfigurationSchema`). A field that appears only in a
config-flow step does not count. Two tokens that differ only in case, or that read one field in both modes, are refused.
The install checks this against the declaration of the staged manifest, loading no assembly, and refuses a token that
names no declared field, more than one field or a field of another type as `invalid_manifest`. `reeve-plugindev pack`
runs the same check on the factory it declares before a release is published ([CLI
reference](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-dev-cli.md#pack-publish-one-build-per-target-framework)).

**Resolution.** When an instance starts, each token the type's grant holds is resolved against that instance's stored
config, with a Password field decrypted and a secret reference resolved. The resolved hosts join the instance's fixed
hosts. A token the grant does not hold resolves to nothing, and an empty field adds no host. A secret reference is
checked only at start, so rotating the secret takes effect at the instance's next start.

A stored value that does not parse starts the instance without that host and raises the repair issue
`config_host_invalid` (a Warning `plugin.issue` alert naming the fields by label). The next start with every such
field valid or empty clears it. Saving an instance's config restarts it, and the restart resolves the new values.
Editing the field is not a grant change and asks for no consent. `GET /api/plugins/instances/{id}` returns the
resolved hosts as `configHosts`. A field holding a secret reference is not listed.

**Validation on save.** Every owner write of instance config refuses a value that does not parse in its token's mode
with `plugin_config_field_invalid` and the field in `invalidFields` (HTTP 400). This covers creating or editing an
instance through the API, the end of a config or options flow, and an install or update that carries config. A masked
secret that is not being changed (`***`) and a secret reference are not checked on save. A secret that holds `***`
together with other text is refused with HTTP 400, and the stored value stays.

**Where tokens apply.** The resolved hosts feed the HTTP allowlist of the instance's vended client, which re-checks
every redirect hop. Workflow blocks, alert subscribers, config
flows and repair flows run without instance config, so a token grants them no host. A resolved
host passes the same connect-time address rule as any granted host ([network
egress](../architecture/security/network-egress.md#plugin-egress-to-the-lan)): loopback, link-local, cloud metadata,
carrier-grade NAT, multicast and unspecified addresses are refused whatever the owner typed, and RFC 1918 and
unique-local addresses are open. With `Plugins:Egress:LanOnlyThroughOwnerAddresses` on, the owner-typed hosts of a
token still reach the LAN.

**Only the owner sets the value.** A plugin cannot steer its own allowlist. The `settings` facade refuses an
instance-config write that would change a field one of the plugin's tokens reads (`PluginPermissionDeniedException`,
code `settings.config-host-field`). A config or options flow's result counts for such a field only if the owner typed
the value into a Text field, or a Password field without a plugin-supplied default, of a form step with the same name.
A Select answer, a masked prefill, a client-value answer or an answer in a differently named field does not count. A
flow that returns another value creates or updates nothing, ends with an error that names the field, and audits
`plugin.configflow.refused` with reason `unconfirmed-host-fields` (or `invalid-config-fields` for a value that does not
parse). The host never fills a Required field's default into such a field.

**Updates.** An auto-update candidate that requests a host its installed release did not request, such as a token
replacing `"*"` or another field or mode, is held as `hosts_changed` until the owner approves it. Approving adds only
the new hosts to the grant. A plugin that finds its targets itself, such as a Matter controller, keeps `"*"`.

The raw value is never logged, audited or put into a repair issue, because a URL can carry credentials.

## Sidecars

A plugin that needs code outside the backend process declares a `deployment` section: a closed,
versioned schema of managed workloads, each pinning an exact image digest for that plugin version. A
tag-only reference requires an explicit operator opt-in.

Installing or updating the plugin deploys or updates its sidecar as one unit; nothing about the
plugin needs to be known by the deployment chart or by the operator. The plugin requests
`workloads.deploy` to declare workloads and `workloads.command` to command its own sidecars, and that
facade binds to the calling instance, so a plugin can never command another plugin's workload.

See [sidecar workloads and the session plane](adapter-microservice-pattern.md).

## Calls between plugins

A plugin invokes another by plugin type id with a **string** payload and gets a string back. The host
neither defines nor inspects the payload. The producer opts in by exporting a handler; the consumer
needs the `plugins.invoke` grant. There is no target allowlist and no extra permission code.

Serialization and meaning are a contract between the two plugins. Calling a type with no running
peer-callable instance is a distinct error from an empty reply; calling a type with several running
instances without naming one is another. Call depth is capped so a cycle terminates. Peer invoke
resolves through the instances that run on the replica and those that run in a pool, each
instance id once; a call to the second kind goes to the instance in its pool, so it can end as not available when
the pool is not connected and as a failed call when it may have run. While the pool is not connected, an empty
peer list or a not-available error means "not now", not "no such peer", so the plugin re-queries or retries.

Where such a contract is a **category** rather than one pair's private arrangement, its wire shape
ships in `Reeve.PluginAbstractions` so the two sides cannot drift and neither has to copy the other's
file. `CameraEventSourceContract` is the first: how a plugin that detects motion, objects, sounds or
speech reports them to the plugin that owns the camera device, which republishes them as its own. The
host still neither defines nor inspects the payload — the type is there for the plugins, not for it,
and the version field in the frame, not the package version, is what a receiver refuses on.

## Multiple replicas

Every replica offers every installed plugin type and reads its manifest, and what differs is where an instance runs. A plugin has one copy: its instances run in the pool its type is assigned to, in that pool only, which every replica reaches
through its own client of the pool. The replicas read the loaded build of such an instance from the pool's
report, and a call for it goes straight to the instance.

### Plugin instance health

Two answers travel on every `/api/plugins/instances` response, for two kinds of caller:

| Field | Means | Read by |
|---|---|---|
| `healthStatus`, `healthMessage`, `healthReplicaId` | The fleet's verdict, the same from every replica at the same moment where the published sections are read. `healthReplicaId` names the replica whose own plugin report decided it, null when a workload, the session or the pool did. `reportedAtUtc` is when that replica published the report, read from the published status, and is absent when the serving replica read its own report live. | SPA plugin card (chip, tooltip, message); System status Plugins box (the same view, server side); System status Devices box (its session-lost fact) |
| `replicaHealthStatus`, `replicaHealthMessage` (with `replicaId`) | The serving replica's own live `GetHealth` report, to confirm an action taken on that replica. | SPA reload modal (success, failure); SPA starting poll (with the fleet verdict: either `Unknown` keeps it polling) |

The mobile app reads neither. Workload state and the adapter session are shared, so two replicas compute them from the
same rows. The plugin's report is shared only where the fleet's reports are read, and the pool input is read only
where they are not (the list ends with it):

1. **The plugin's own report, from the replicas' status reports.** Each active replica is asked for its status report,
   which carries the `GetHealth` report of every instance it runs, has faulted or holds for a secret (`PluginHealth`,
   messages cut to 300 characters). The report is the last one the pool gave, so a hung plugin never silences the
   replica's report. A Faulted report from any replica wins (a load failure is that replica's fact); otherwise
   the report of the replica holding the instance's adapter session; with no owner, the worst (Unhealthy, Degraded,
   NotConfigured, Healthy, then Unknown), a tie going to the lowest replica id. No report at all reads Unknown. A host
   that cannot read the fleet reads its own live report (an instance it does not run is no report).
2. **Workload state**, folded across the instance's workloads, which leaves a suspended workload out: `Failed` makes it Unhealthy with the redeploy route in the message; `Degraded`, `VersionSkew` and
   `Unknown` Degraded; `PendingConfiguration` and `AdoptionPending` NotConfigured; every workload suspended Degraded.
   `Deploying` and `Switching` leave the status as it is and add their name and the workload's state message to the message.
3. **The adapter session**: a session the installed manifest owes and that reads absent
   makes it Unhealthy and marks it session-lost, unless a session workload is deploying, switching, waiting for its
   parameters or adoption, suspended or terminating, or no replica reports the instance at all within two minutes
   of its last change (a plugin start and a status interval). A plugin's own Unknown explains nothing. An
   unreadable session adds nothing.
4. **The pool of a pooled instance.** On a host that reads its own live report (one that cannot read the fleet) the pool is read from this replica's own pool clients: when the
   instance's plugin type is pooled and this replica's client of the pool the type is assigned to is not connected, and
   the picked report is Faulted, Unhealthy or Unknown, unless the instance has a standing fault that does not carry that
   pool ([a pool that is not connected raises one
   alert](../architecture/plugins.md#a-pool-that-is-not-connected-raises-one-alert)), the verdict is Faulted with the
   text "The pool '<id>' that runs this plugin is not connected." ([plugin pools](../operations/plugin-pools.md)), the
   cause `Pool` and no replica id. It replaces the verdict of the first three inputs for those reports: the workload reasons and the
   plugin's own text are left out of the message. A Healthy, Degraded or
   NotConfigured report keeps the verdict of the first three inputs. A pool counts as absent while no client of this replica is connected to it ([what "not connected"
   means](../operations/plugin-pools.md#what-not-connected-means)).

Without the fourth input the status is the worst of the three, and the message puts the host's reasons before the
plugin's own text (`… Plugin: <report>`). A disabled instance reads Unknown, "The instance is disabled.", on every
replica.
`HostUpgradeReason`, `ArtifactRejectedReason`, `WaitingForSecret` and `ReplicaId` stay per replica.
One request reads the workload rows once for all instances and the session presence in one batch.

| Status | Means |
|---|---|
| Healthy | The picked report is Healthy, no workload needs attention, and the owed session is connected. |
| Degraded | The picked report is Degraded, or a workload is Degraded, VersionSkew or Unknown, or every workload is suspended. |
| NotConfigured | The picked report says so, or a workload waits for its parameters or its adoption. |
| Unhealthy | A workload is Failed, or the owed adapter session is not connected on any replica: its devices cannot be reached. |
| Faulted | A replica could not load or start the plugin, or the pool its type is assigned to is not connected and the host reads its own live report (cause `Pool`). |
| Unknown | No replica reports the instance running yet (with an owed session absent, for two minutes at most), or it is disabled. On a host that reads its own live report an enabled instance with no report becomes Faulted when its pool is not connected. |

The cause (`Plugin`, `Workload`, `Session` or `Pool`) travels in the `unhealthy` list of the System status Plugins box
(`cause` of each entry), which links an instance with the cause `Pool` to the Pools tab, for every pool, and leaves it
out of the box's list of faults. The `/api/plugins/instances` response carries the status, the text and
`healthReplicaId`, not the cause, so the plugin card shows the text only.

The System status Plugins box needs attention for every enabled instance at NotConfigured or worse. During a rolling
upgrade a replica on another build answers with its own report, and a section without `PluginHealth` is no report from that replica.

### Cross-replica convergence

Every replica reads the installed plugin types from the installation records and registers each from the manifest stored on
its record. It needs no file for that and downloads nothing. It reads the records at boot, after a change of
one of them, every 60 seconds, and before it answers a request that names a type it does not know. An uninstalled type is
withdrawn the same way. A record this host cannot use is refused with a reason and does not affect the other types
([every replica reads its plugin types from the installation
records](../architecture/plugins.md#every-replica-reads-its-plugin-types-from-the-installation-records)).

The plugin instance response includes `replicaId`, identifying the replica that supplied its
loaded assembly hash and other local plugin state. Diagnostics also names the
serving replica. These values can differ between requests routed to different replicas.

A plugin update commits the version in the database and waits for no replica; every replica then loads it by itself.
See [running multiple replicas](../operations/running-multiple-replicas.md#a-plugin-update-reaches-every-replica-from-the-database).

- **Never keep device state in plugin memory.** A pool process is replaced or moved, so a cache goes stale and produces wrong behaviour.
- Take a lease from the connection-ownership facade before opening a long-lived connection, observe
  its `Lost` token (or poll `IsStillOwnedAsync`), and self-fence when it is lost. `Lost` is final. It fires at disposal and
  when the instance stops, reloads or moves to another pool. A probe failure counts as lease loss. A follower is **healthy with a follower annotation**,
  not degraded.
- A `null` lease from `TryAcquireAsync` means "not now", never "never": the instance still holds the resource. A plugin
  retries on a bounded interval, and again after `Lost` fires or its connection is evicted, or it never connects.
- Do not build a leader election on the broker or on the distributed cache. The cache does offer
  set-if-absent (`TrySetAsync`, one atomic round trip), but winning it is not a lease: it has no
  fencing and no renewal, and the winner may already be gone. Use it for a value that must be
  **the same in every process that runs your plugin** — a credential the plugin mints once and hands to its workload,
  say, as long as it can hand out a new one when the cache was emptied — and take the connection-ownership lease for anything that must be **done by one process**.
- **Never mint a per-process secret for something a single peer verifies.** A `readonly` field
  initialised from a random generator is a different value in every process's plugin object, so
  whichever process configured the peer last is the only one that can then talk to it; every other
  process, an earlier process of the same pool included, is refused, deterministically and for as long as the process
  lives.
- Plugin object storage is shared across replicas but last-write-wins, with no version precondition.
  Pair it with a fixed-resource lease when mutual exclusion matters. Switching its backend to the
  filesystem makes it silently per-replica.
- An operator's edit restarts your instance. The PUT advances a revision on the instance row, and the replica that runs
  the instance (the pool, for a plugin) rebuilds a copy still on an older one — so configuration read
  at start is applied within moments of the save. A newer
  edit supersedes a start still under way: the host cancels the token it gave `StartAsync` and discards the instance if
  it returns anyway. Writes your plugin makes to its own settings stay state: they advance nothing and restart nothing.
- A device command runs on the replica that received it, or in the pool the instance runs in: the plugin instance is resolved from the instances that run on the replica, else from its proxy of the pool.
  Code without the lease passes the command on with
  `IPluginConnectionOwnership.SendDeviceCommandToHolderAsync`, and a resync with `TriggerResyncOnHolderAsync`; the
  pool runs the instance's own `IInputPlugin` method when the instance holds the lease on that resource. A forwarded call
  is refused if it reaches the facility again on the same async flow, and the call fails fast when there is no
  holder. See [connection ownership](../development/plugin-authoring.md#connection-ownership).

## Which entry file loads

A release's `reeve-plugin.json` names its entry; the host never globs a filename. For an installed type the host reads the
manifest stored on the installation record.

A flat manifest has one build, at the root of the artifact. A `builds` list has one build per target framework, in
`<framework>/`, and a replica chooses among them each time it registers the type, so a host whose runtime or version
changes picks again after its restart without a new download. The choice is one pure function of the declared builds, the running runtime's
major, the platform, the SDK version the host provides and the compatibility switch; nothing names a runtime major. For a .NET plugin:

0. A list in which no build declares a `minSdkVersion` is refused `sdk_floor_missing` before anything else.
1. Candidates are the builds whose framework major is at most the runtime's. None: `target_framework_unsupported`,
   naming the lowest framework the release offers. The compatibility `warn` switch does not reach this refusal.
2. Of those, the builds whose `minSdkVersion` the SDK of this host meets (same major, at least the floor). None: the
   refusal of the best-ranked candidate (`sdk_too_old`, `sdk_major_mismatch` or `sdk_floor_missing`), naming its floor
   and the SDK the host provides; under `warn` the highest candidate loads when
   its refusal is `sdk_too_old`, and the load is audited as `plugin.compatibility.warned`. A build that meets its
   floor is preferred whenever one exists.
3. The highest framework wins; frameworks compare as numbers (`net100.0` ranks above `net99.0`).

A native plugin's list has one build per platform, in `linux-x64/` and `linux-arm64/`. The host takes the build of the
platform the backend runs on and judges its floor as above. None: `runtime_identifier_unsupported`, with the platforms
the plugin is built for; the `warn` switch does not reach it.

The floor of a flat manifest is judged by the same rule. A refusal is applied before anything is registered: the type is
not offered, its reason is recorded as the type's registration occurrence, a start of its instances fails with that text,
and the replica that served the install audits `plugin.load.rejected` when a newer Reeve cures it. The refusals are named
`target_framework_unsupported` (the framework), `runtime_identifier_unsupported` (the platform), `sdk_too_old`, `sdk_major_mismatch` and `sdk_floor_missing` (the floor),
`declaration_missing` and `invalid_declaration` (the `declared` section), `manifest_unreadable` (a manifest that cannot be
read), `not_stored` (a record without a manifest or a digest: install the plugin again) and `reserved_plugin_type_id`. What
an install reads for each is in
[the table of an install's outcome](../architecture/plugins.md#an-install-reports-why-its-version-is-not-offered).
The install gate judges the declaration of the manifest of that selected build and loads no assembly.

The signature is verified at the install, which records the result on the installation, and again when the trusted keys
change. Under `Plugins:RequireSignature` a type whose recorded result is not *verified* is refused with
`signature_rejected`. Without it the result is shown and refuses nothing. An installation whose repository was removed is
judged against the key that verified its install, unless that key has since been revoked. A development build has no
installation record and is offered without a signature check.

The install gate and the auto-update pre-check run the same selection on a `builds` list, before any download, so the
refusal and the floor it names are the selected ones. A `targetFramework` is `netN.0` with N below 1000, a `runtimeIdentifier` is `linux-x64` or `linux-arm64`.

A development build is a plugin directory below `Plugins:PluginsDirectory` with a manifest that carries its `declared`
section. The option is empty by default. A build found there wins over the installed type of the same id until it is
removed. A `Reeve.Plugins.*.dll` with no manifest beside it is not found.

## Reload

The host reloads no instance because a file changed; that is always an operator's action. An operator's reload goes to the supervisor of the instance's pool, which stops the running copy and
starts the installed build of the type. An instance that is not
running answers 409, a pool that does not answer in time answers 504 `plugin_operation_unconfirmed`, and a pool the replica
cannot reach answers 503 `plugin_pool_unreachable`. A build the pool or the manifest's checks refuse fails the start, and the
instance reads `Faulted` with the refusal's text. The request is audited as `plugin.reload.requested` and as
`plugin.reload.completed` or `plugin.reload.failed`. Every device owned by the reloading instance is offline from stop until
restart; the confirmation lists those devices and requires an explicit acknowledgement.

## Frontend

**A plugin contributes zero code to the frontend.** It ships a configuration schema plus
server-driven views the frontend fetches as a component kind and a payload and renders generically.
Core handlers key on capability or kind, never on plugin identity, and author-supplied text is
rendered quarantined and attributed to the plugin author, never as product copy.


## Secret references

The Secrets → Secret providers tab can request a cluster refresh with `secrets.bind`; it confirms when the refresh is done.

After start-up, each replica checks stored plugin configuration references, workload password references and configured secret `_REF` settings once. Unresolved occurrences are logged with provider and path plus owner metadata, without logging secret values. Startup continues if a reference cannot resolve. `/health/details` reports that replica's last successful unresolved count and scan time, or a null count if the scan failed, to a `home.manage` caller only. Periodic and requested refresh passes read plugin and workload references only. The page reports that the refresh is done, or its error.

Plugin configuration keeps provider references in the stored field as `ref:<provider-id>:<path>#<key>[@<version>]`. The host resolves references for secret-bearing fields before it creates a plugin instance. A failed resolution puts that instance in a waiting state, and its pool's supervisor retries the start with back-off. Management responses show the reference, while config-flow answers remain redacted. Binding and unbinding require `secrets.bind` and are audited. Workload deploy resolution, the start-up scan and refresh provider calls write `secrets.resolve_failed` with the reference and failure kind, never the resolved value, once per reference and replica until a provider call succeeds. Management updates retain the stored value when the submitted field is `***`.

The default refresh interval is 15 minutes and is set with `SecretReferences:RefreshIntervalSeconds`. `POST /api/secrets/references/refresh` runs a pass at once and answers `202` when it is done, or `503` with the reason when it failed. A pass runs once in the home as the background step `secret-references`. Every replica reads the referenced secrets again and reports only the names whose value changed in its memory. Then each enabled plugin instance that uses a changed name is restarted once. A replica that does not answer is named in the log and left out. A provider that is down changes nothing: the last value stays in use.

### Secret references in plugin configuration

A plugin configuration value may be stored as a `ref:` reference only for a Password or otherwise
sensitive field, after the caller has `secrets.bind` and the provider path passes its configured prefix
policy. Plugins receive the resolved literal through instance configuration reads; submitted references
remain stored as references. The plugin facade does not allow a plugin to write the instance's raw
`settings` row. Nor does it let a plugin change a field one of its `config:` host tokens reads; such a
write is refused whole with code `settings.config-host-field`
([config host tokens](#config-host-tokens)). Configuration flows redact a referenced sensitive field as set, and preserve the
reference when an unchanged mask is submitted. A masked or unchanged value retains its stored raw form
byte-for-byte, including unreadable ciphertext; only a genuinely new literal is encrypted on write.

Management updates read the stored value, decide the binding, merge masks, validate, save and advance the revision
under one lock, so permission checks use the value current at the write. A field the loaded schema marks as ordinary
refuses a reference. Instance create, update and repository update encrypt Password and sensitive fields at rest. An
OAuth2 step may carry a reference as its client secret only when it equals the answer to a secret-bearing flow field
and the submitter holds `secrets.bind`.

Authenticated operators can read the deployment-wide `requireReferences` setting at `GET /api/secrets/policy`.
Operators with `secrets.bind` can list provider capabilities at `GET /api/secrets/providers`,
browse allowed paths at `GET /api/secrets/providers/{id}/browse`, list pinned versions at
`GET /api/secrets/providers/{id}/versions`, and test a reference with
`POST /api/secrets/providers/{id}/test`. Test responses and audit records contain only resolution status,
character length, and an error kind; they never contain the resolved value or provider error body. The
provider list also returns the deployment-wide `requireReferences` policy with the provider collection.

The host caches successfully resolved values. Normal reads use that cache. The step `secret-references` runs once in the
home and asks every replica to read the referenced secrets again and to name those whose value changed. Values never
leave a replica. It then restarts each affected instance once, without changing the stored config revision. A replica
drops cached references that no instance uses. An instance that could not be restarted fails the pass, whose error names
it; restart it on its page. Failed refreshes retain the last good value for running instances. A fresh process with no cached value waits
for the reference and retries with backoff rather than starting with an empty setting.
