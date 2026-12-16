# Plugin authoring guide

How to write a Reeve plugin. Read [plugins](../reference/plugins.md) first for the model: the lanes, the trust position, isolation and the multi-replica rules this guide assumes.

What a plugin compiles against and the tools around it are in [the SDK repository](https://github.com/reeve-iot/reeve-sdk): the packages and their contract rules, the `reeve-plugindev` tool ([reference](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-dev-cli.md)), the `dotnet new reeve-plugin` template, the test kit ([reference](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-testkit.md)), the WebAssembly ABI (`wit/`) and the Rust, Go and Python guest SDKs. This guide is what the platform adds: the manifest the host reads, what the host enforces at install and at load, and how a plugin behaves across replicas.

## Common mistakes

These mistakes compile and fail silently or break the protocol.

| Mistake | What happens | Do this instead |
|---|---|---|
| Bumping the SDK package version | The release pipeline re-derives `minSdkVersion` from the resolved SDK version. Nothing fails at build or publish, and the plugin refuses to install on a Reeve that provides an older SDK. | Bump the SDK only when you intend to raise your SDK floor, and say so in the release notes. |
| Marking a permission `required: true` | It blocks the install when the code is not granted at first setup. It is not a hint. | Mark it required only if the plugin cannot start without it. |
| Deriving the sensitive-field set from the static schema | A config-flow plugin's static schema is typically empty, so every secret is written to the settings store in plaintext. | Union the sensitive set from the per-step field declarations. |
| Keeping device state in plugin memory | The cache goes stale and the plugin acts on wrong data. | Read through the host and hold nothing. |
| Causing an effect from an observation observer | Where observation replication is on and a copy runs beside the owner's, the observer runs on every replica but the owner, so a device event or reply it emits happens once per replica, on top of the owner's. A native plugin has one copy on a cluster and is never observed there. | Apply state only and leave effects to the ingestor. See [adapter frames and observation](#adapter-frames-and-observation). |
| Opening a long-lived connection without a lease | A native plugin has one copy, but while a pool is replaced or a type moves to another pool, the instance can run in two processes for up to the grace of the session, and a frozen pool for a moment after it; each opens its own socket to the same device. | Take a connection-ownership lease, observe its `Lost` token or poll `IsStillOwnedAsync`, and close the connection on loss. |
| Reading a `null` lease as final | The replica is not serving yet or is fenced, or a peer owns the resource. The connection never opens, or opens only at the next discovery scan. | Retry the acquire on a bounded interval and after `Lost` or an eviction. See [connection ownership](#connection-ownership). |
| Timestamping a broadcast reading with the process's clock | Where more than one process hears one message (a WASM plugin runs on every replica, and an unshared subscription reaches every process that holds it), each passes a different time, so each stores its own telemetry row and a DeltaUsage meter bills it once per process. | Pass the device's clock, or the receipt time only where one process hears each message. Otherwise leave it null. |
| Returning the `Faulted` health status | Faulted is host-set and means "threw during start". Returning it destroys the only signal that separates a crash from "not started yet". | Return degraded or unhealthy with a message. |
| Throwing on a missing capability | An existing installation does not gain a newly requested permission on upgrade. | Check for the capability and degrade to an actionable unhealthy state. |
| A device credential in a fixture | Tests assert on shape, so a real secret produces a green suite and no signal. | Keep credentials out of source, test constants, example configuration, published artifacts and diagnostics exports. |
| A static reference to a socket or native handle | It blocks the load context from unloading, and an unload can orphan a live connection. | Dispose in the unloading handler. |
| Serializing your own types after `DisposeAsync` returned | The type is cached in the pool process again after the pool released it, and your load context stays loaded until the pool retires another context. | End background work in `StopAsync`, and prefer a source-generated context. See [serializing your own types](#serializing-your-own-types). |
| Parsing an operator-supplied address with the framework parser | It accepts historical shorthand, so a three-part or zero-padded address resolves to a different host than the operator typed. | Parse strictly. |

## Project setup

A plugin lives in its own repository. The product tree carries no plugin source. The versioned SDK package, the compatibility check and the publisher index keep plugins consistent with the host, so a breaking SDK change surfaces at your build, not at someone's runtime. A repository that holds several plugins still builds and tests every plugin on each change, and publishes each one on its own version bump.

Reference only the published packages: the plugin abstractions, the contracts, the authoring helpers, the sidecar wire-protocol contracts if you write a sidecar client, and NuGet packages. Never reference the product source tree. See [what a plugin may reference](../reference/plugins.md#what-a-plugin-may-reference).

## The manifest

`reeve-plugin.json` travels with the artifact and is saved in the install directory. Field names are case-sensitive.

| Field | Required | Notes |
|---|---|---|
| `pluginTypeId` | yes | Stable identity. It must equal the plugin type id the assembly exports: an assembly that exports no plugin of that id is refused `type_not_found` at the first use of the type. It is lower case: install rejects an upper-case letter (`non_canonical_plugin_type_id`) and leading or trailing whitespace (`padded_plugin_type_id`), an id containing `:` and the ids `.` and `..` (`reserved_storage_namespace`, because the id is the plugin's object-storage namespace). The id `system` and the `api/plugins` route segments (`types`, `instances`, `repositories`, `marketplace`, `config-flow`, `oauth`, `diagnostics`) are reserved (`reserved_plugin_type_id`). `reeve-plugindev validate` refuses all of these too, except an upper-case letter, which only install refuses. |
| `version` | yes | Strict three-part semantic version. |
| `displayName` | yes | Shown to operators. |
| `loader` | no | `native` (default) or `wasm`. The `wasm` lane is [experimental](../architecture/plugins.md#the-wasm-lane-is-experimental). |
| `dllAssetName` | yes (native) | The entry assembly filename: a plain filename matching a strict pattern, with no path separators. |
| `moduleAssetName` | yes (wasm) | The module filename, ending in `.wasm`. A native manifest must not set it. |
| `abiVersion` | yes (wasm) | The WASM ABI the module targets. The host accepts major version 1 only. A native manifest must not set it. |
| `capabilities` | no | Strings naming what the plugin provides: `input`, `output`, `notification`, `trigger` or `block`. `reeve-plugindev validate` refuses a declared `input`, `output` or `notification` the factory's plugin type does not implement, and the marketplace filters on the list. |
| `sha256` | yes, unless `builds` | Lowercase hex digest of the artifact. |
| `builds` | no | One entry per target framework, written by `reeve-plugindev pack`. See [publishing builds](#publishing-builds-for-several-runtimes-reeve-plugindev-pack). |
| `signature` | no | Base64 ML-DSA-65 over the build or file digest and the manifest digest. See [distribution](../reference/plugin-distribution.md#signing). |
| `signedBy` | no | Free-form publisher label. |
| `permissions` | no | See [permissions](#permissions). |
| `minSdkVersion` | yes | The lowest Reeve SDK the build runs on. You commit it in the source manifest, and `pack` writes it in each build as the higher of that and the SDK the build resolved. Enforced, see [compatibility](#compatibility-is-enforced). A value that is not a version, or a manifest that also declares `minBackendVersion` or a `compatibility` block, is refused at install. A build without it is a build from before the SDK split and is refused as `sdk_floor_missing`. |
| `deployment` | no | Sidecar workloads. See [sidecar workloads](../reference/adapter-microservice-pattern.md). |
| `discoveryMatchers` | no | Prefill rules for discovery candidates. |
| `declared` | yes (native) | What the backend reads from a native plugin's code, generated by `reeve-plugindev`. Never written by hand: see [the declaration](#the-declaration). A WASM manifest must not carry it. |

### Permissions

```json
"permissions": ["http.outbound", { "code": "workloads.deploy", "required": true }],
"deviceTypes": ["Light", "Switch"],
"hosts": ["api.example.com", "*.example-cdn.com"]
```

`deviceTypes` and `hosts` sit at the manifest's root, beside `permissions`. An installed plugin is granted the manifest's `hosts`, and `IPluginFactory.RequestedHosts` mirrors that list.

- Permission codes come from a closed list and match case-sensitively. An unknown code fails the parse.
- `deviceTypes` are canonical stable names, parsed case-insensitively. Numeric strings and unknown names are rejected. Empty means all device types.
- Empty `hosts` means deny-all outbound HTTP over the vended client. Declaring `http.outbound` without hosts is a validation error, and hosts without `http.outbound` are meaningless.

| Host token | Matches |
|---|---|
| `api.example.com` | Exactly that host, any port |
| `api.example.com:443` | That host on that port |
| `api.example.com:*` | That host on any port |
| `*.example.com` | Exactly one DNS label |
| `**.example.com` | One or more labels. `**` must be the first label. |
| `*` (sole entry) | Any host |

A fixed entry is a DNS name in the [host pattern grammar](../architecture/security/network-egress.md#host-patterns). A wildcard is allowed only as the first label, and a scheme or path is refused. An IP address (`192.0.2.20`, `[2001:db8::20]:8443`, `::ffff:192.0.2.20`, or one written with non-ASCII digits) is refused as `invalid_manifest` by an install, an update, the index sync and `reeve-plugindev pack`. An address belongs to the owner's network, so request it through a `config:` token. A plugin already installed with such an entry keeps loading, but its next release is refused until it drops the entry.

A granted host may resolve to a private LAN address (RFC 1918 or `fc00::/7`) without an opt-in. Loopback, link-local, cloud metadata, carrier-grade NAT and multicast addresses are always refused at connect, whatever the grant. An installation can turn on `Plugins:Egress:LanOnlyThroughOwnerAddresses`, which refuses a LAN address reached through a fixed manifest name. Design a plugin that targets a local device to take its address from configuration through a [`config:` token](#hosts-the-owner-types-config-tokens).

The vended client buffers at most 4 MiB of a response body by default (`Plugins:Egress:MaxResponseContentBufferBytes`). The cap applies only when the client itself buffers the body: `GetStringAsync`, `GetByteArrayAsync`, and `GetAsync` or `SendAsync` with the default `HttpCompletionOption.ResponseContentRead` fail with an `HttpRequestException` past it. After `HttpCompletionOption.ResponseHeadersRead`, or with `GetStreamAsync`, no read of the content is capped (including `ReadAsStringAsync`, `ReadAsByteArrayAsync`, `LoadIntoBufferAsync` and `ReadFromJsonAsync`), so a plugin that reads a body that way must bound how much it reads.

The host logs every call through the vended client by method, host, status and duration, never by path, because the
path may hold a credential. A native plugin's call is a line of its binding's log, and no trace span is exported for it.
The path is recorded as a fingerprint. To get a readable record, name a route template on the request. The host keeps no
text from the real path.

```csharp
using var request = new HttpRequestMessage(HttpMethod.Post, webhookUrl);
request.Options.Set(PluginHttpRequestOptions.PathTemplate, "/api/webhooks/{id}/{token}");
```

Name the variable segments and never interpolate a value into the template (a template that repeats a long segment of the real path is discarded for the fingerprint). `pack` stamps the `minSdkVersion` that this option needs, so do not lower it by hand. WASM plugins cannot name a template, and their calls are always fingerprinted.

### Hosts the owner types: `config:` tokens

A `hosts` entry `config:{key}:{mode}` requests "the host the owner typed into the config field named `{key}`". The owner grants the rule once per plugin type, and each instance reaches only the host its own config names. The host's rules are in [Config host tokens](../reference/plugins.md#config-host-tokens).

| The plugin reaches | Request |
|---|---|
| A fixed service, such as a vendor cloud | Its host name: `api.example.com`, `*.example-cdn.com` |
| A device or service whose address the owner enters: a camera, a broker, a bridge | A `config:` token |
| Targets it finds itself, with no field the owner types into, such as a Matter controller using operational discovery | `"*"` |

A token may sit beside fixed hosts. `"*"` stands alone. Build the token from the same name the config schema uses, so a renamed field cannot leave the token behind:

```csharp
public sealed class CameraSettings
{
    public string OnvifHost { get; init; } = "";
}

public IReadOnlyList<string> RequestedHosts =>
    [PluginHostTokens.FromConfig(nameof(CameraSettings.OnvifHost), PluginConfigHostMode.Host)];

public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
[
    new(nameof(CameraSettings.OnvifHost), "ONVIF address", PluginConfigFieldType.Text,
        Required: true, Sensitive: false, DefaultValue: null, Description: "Host name or IP, optionally host:port"),
];
```

The manifest lists the same string:

```json
"minSdkVersion": "1.4.0",
"permissions": ["http.outbound"],
"hosts": ["config:OnvifHost:host"]
```

**Mode.**
- `PluginConfigHostMode.Url` reads an absolute URL (`http://192.0.2.20:8899/onvif`) and allows its host on the port it names. Without a port, it allows the default port of `http`, `https`, `ws`, `wss`, `mqtt` or `mqtts`. A URL of any other scheme, such as `rtsp://`, needs an explicit port, so say so in the field's description.
- `PluginConfigHostMode.Host` reads a host name or IP (`camera.local`, `192.0.2.20:8899`) and allows that host on the given port, or on any port when none is given. A separate port field needs no token.
- In both modes an IPv4 address is accepted only as four decimal numbers without leading zeros. `192.000.002.020`, `0x7f.1` or `127.1` is refused rather than read as another address.
- A field is read in one mode. Two tokens that read it as both a URL and a host are refused.

**Field.** The token names exactly one `Text` or `Password` field of the instance `ConfigurationSchema`. A field that only a config-flow step declares does not count, and `Select` is refused. A `Password` field works: the host reads it decrypted, with a secret reference resolved when the instance starts.

**No default.** Give the field no `DefaultValue`. The host never fills a declared default into a field a token reads. A required field left empty is refused. An optional one left empty adds no host, and the plugin should report itself not configured.

**Config flows.** A flow's result counts for the field only when the owner typed that value. Ask for the address in a `Text` (or default-less `Password`) step field named exactly like the config field, and return the owner's value unchanged: do not add a scheme, a port or a trailing slash. An address picked from a `Select` does not count. To offer a discovered address, prefill a `Text` field with it for the owner to submit. Otherwise the flow saves nothing and tells the owner the plugin must ask for the address.

**Where it applies.** Only a running instance reaches the host. A config or repair flow, a workflow block and an alert subscriber get no host from a token. Do not probe the address in a flow. Let the instance report an unreachable address through its health or a repair issue.

**Changes.** The plugin cannot change the field. The `settings` facade refuses a write that changes it, with code `settings.config-host-field`. The owner edits it, and the edit restarts the instance on the new address.

**Release.** `reeve-plugindev pack` loads each build to check that its factory backs every token with one `Text` or `Password` field, the check the host runs at install ([CLI reference](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-dev-cli.md#pack-publish-one-build-per-target-framework)). A release that changes its hosts, for example from `"*"` to a token, is held for the owner's approval instead of updating automatically.

Every client that `IHttpEgress.CreateHttpClient` vends runs the same guarded, allow-listed and logged pipeline. `PluginHttpClientOptions` takes a `Timeout` and `TrustedCertificates`.

### MQTT: bring your own client

The host has no MQTT client and Reeve ships no broker. A plugin that talks to an MQTT broker ships its own client
library, such as MQTTnet, and connects to the broker the owner types into its config. It needs no permission for
that connection: like any raw socket it passes neither the host list nor the address check. A manifest that requests
`mqtt.outbound` is refused as an unknown code. The WASM lane has no MQTT, so such a plugin is a native plugin.

The client carries what the host does not: a client id unique per replica (build it from `IPluginHostServices.ReplicaId`,
the instance id and the connection's role; for a native plugin, which has one copy, `ReplicaId` is the id of the backend
that hosts its pool and changes when the pool moves, and an id derived from it stays unique because there is one copy),
reconnects and resubscription, and TLS checked with `IHostTlsTrust`. A connection that publishes a retained status topic
with a will is opened only by the process that holds the instance's connection-ownership lease, so the dropped link of a
second process does not mark the topic offline.
[reeve-common-plugins](https://github.com/reeve-iot/reeve-common-plugins) has three plugins written this way.

A plugin build that still uses `IMqttEgress` is refused with `preflight_host_type_missing`: the pool refuses it when
it describes the assembly, at the first use of the type on each pool process, and `reeve-plugindev validate` refuses it
before the build is installed.

### Compatibility is enforced

A plugin depends on the Reeve SDK, never on an application version. `minSdkVersion` is the lowest SDK the build runs on, and the host provides one SDK version. The build runs when that SDK is in the same major version and at least the floor; otherwise the host refuses it with `sdk_too_old`, `sdk_major_mismatch` or `sdk_floor_missing` ([the rule](../architecture/plugins.md#a-plugins-floor-names-the-sdk-and-one-rule-judges-it)). The operator can switch enforcement to warn, which loads a build refused as `sdk_too_old` and audits a warning instead; a major mismatch and a missing floor are refused in both modes. The check runs at install, at reload and at cold start. Anything a plugin can depend on is in the SDK contract, the manifest vocabulary included, so a manifest field the host starts to accept is an SDK release, and a plugin that uses it names that SDK as its floor.

Your release pipeline reads the resolved plugin-abstractions package version out of the build's dependency file and stamps it as `minSdkVersion` (the higher of that and the floor committed in your manifest). The contract is therefore mechanical, and bumping the SDK raises your floor. A plugin built before the SDK split, with `minBackendVersion` or no floor, is refused until it is rebuilt against SDK 1.4.0 or later and released again; its signature must be ML-DSA-65 as well ([signing](../reference/plugin-distribution.md#signing)).

### The declaration

A native plugin's manifest needs a `declared` section: what the plugin's code says about itself, in the form the
backend reads without loading the code. It holds the factory section (display name, description, category,
configuration schema, discovery matchers, requested permissions, device types and hosts, and whether the factory
supports the config flow) and the parts section (the workflow blocks, triggers and alert subscribers, ordered by type
id and class name). The tool generates it and checks it. Do not write it by hand: `reeve-plugindev declare` rewrites
it from the build, `pack` writes it into the packed manifest, and `validate` compares it with the code.

Pack with the `Reeve.PluginDev` of the SDK you build against and leave the SDK reference where it is. `pack` sets each
build's `minSdkVersion` to the higher of the committed floor and the SDK version the build resolved, so a release
built against SDK 1.4.0 installs on every Reeve that provides SDK 1.4.0 or a later 1.x. Raise the SDK only when the
plugin needs a member it adds; your users then upgrade the platform first.

- **Where it lives.** In the packed manifest of a release, which is the manifest the backend installs, and in the copy
  of `reeve-plugin.json` in a build output when `declare` runs there (a generated project's build does). The manifest
  you commit does not hold it: `pack` never writes the source manifest.
- **One plugin type per assembly.** The entry assembly exports at most one plugin type (a block-only or trigger-only
  plugin exports none), and its type id is the manifest's `pluginTypeId`. `declare` and `pack` refuse an assembly with
  several, and a build that references an assembly it does not ship and the plugin host does not provide.
- **The schema version.** `declared.schemaVersion` is 1, and a backend reads a section whose version is at least
  `PluginDeclarationSchema.Minimum` (1); a lower one is refused with the advice to pack again. The records the section
  holds grow only by members a reader can do without, which the strict reader exempts from its required set when they
  are added; a member a reader needs raises that minimum, so a release packed before the change must be packed again.
- **The bounds.** At most 256 blocks, 64 triggers, 64 alert subscribers and 256 entries in any other list, 2048
  characters in any text, and 1 MiB for the whole manifest. A refusal names the member path
  (`declared.parts.blocks[1].inputs[0].type`) and never a value.
- **What stays hand-written.** Everything else in the manifest: the identity and version fields, `capabilities`,
  `permissions`, `deviceTypes`, `hosts`, `deployment`, `discoveryMatchers` and the committed `minSdkVersion`.

A native plugin directory needs a `reeve-plugin.json` that carries the section. The backend finds a native plugin only
through its manifest and loads no assembly itself, so a `Reeve.Plugins.*.dll` with no manifest beside it is not loaded
(the host logs an error naming the file and audits `plugin.load.rejected` with the reason `manifest_missing`), and a
manifest without the section makes its type unavailable (`declaration_missing`). The plugin template's build writes the
section into the manifest copy of the build output, so a directory a generated project builds is a plugin directory as
it is. A project that is built without the template has a source manifest without the section, and a backend does not
accept it as it stands: run `reeve-plugindev declare --manifest <path>` on a copy of its manifest beside the built
assembly.

The pool checks the section against the assembly before the first use of the type on each pool process, and refuses the
type with `declaration_mismatch` when they differ (the text names the member path). A declared text that depends on the
runtime environment can differ between the machine that packed the release and the host that runs it, and such a plugin
is refused at its first use on the hosts where it differs. Build every declared text from constants. On a plain install
the refusal is the install's outcome (*Rejected*). An update of a plugin that has a workload is answered 201 and the
refusal comes at the roll's first turn, after the workload has moved: the roll halts, Retry does not change the refusal
(it acknowledges it, and the roll can end with the refused version pinned), and the operator gives the update up and
installs the previous version. `reeve-plugindev pack` refuses builds that declare different things, and
`reeve-plugindev validate` compares the declaration with the code and runs the host-type check; run both before a
release is published.

An install, an update and a sync refuse a native release without the section (`declaration_missing`) and one whose
section cannot be read or fails the checks the backend runs on a factory (`invalid_declaration`); an install also
refuses a section that declares no factory and no part (`nothing_declared`) and one with a block the host refuses
(`block_declaration_refused`). A WASM manifest declares nothing and is refused when it carries the section.

### Publishing builds for several runtimes: `reeve-plugindev pack`

A plugin project lists its frameworks in `<TargetFrameworks>`, plural even for one entry. `reeve-plugindev pack` runs `dotnet publish` once per framework and writes the OCI layer and the manifest that `oras push` uploads. The command, its options, the checks it makes, signing and a release recipe are in [the tool's reference](https://github.com/reeve-iot/reeve-sdk/blob/main/docs/plugin-dev-cli.md#pack-publish-one-build-per-target-framework). What the host reads from its output:

- **Per build.** Each framework lands in `<tfm>/` of the layer. The manifest carries `builds`: one entry per framework with `targetFramework`, the `sha256` of the entry assembly, `signature` when a key is given, and `minSdkVersion`. A single-framework project gets a list of one build. The top-level `sha256`, `signature` and `minSdkVersion` are not written.
- **Declared.** The `declared` section is the same for every framework, and the host refuses a release whose builds declare differently.
- **Signature.** An ML-DSA-65 signature per build over the build's file listing and the manifest, as [signing](../reference/plugin-distribution.md#signing) describes. A manifest written by a pre-split tool, with an Ed25519 signature, is refused (`signature_retired`).
- **Size.** A layer at or above `Plugins:MaxAssetSizeBytes` is refused at install, so `pack` refuses it first.
- **Reproducible.** The layer's entries are sorted with a fixed time and owner, so one commit packs to one digest when it is unsigned. ML-DSA signing is hedged, so two signed packs differ in their signatures.

### Target framework and runtime moves

The SDK packages carry one framework, `net11.0`, the host's. A plugin targets `net11.0`, as the templates do, and compiles with runtime async (`runtime-async=on` in `Features`), as the host does.

When Reeve moves to a newer runtime, the same `builds` list carries the move. List both frameworks in `<TargetFrameworks>`, put code that needs the new APIs behind `#if NET{N+1}_0_OR_GREATER`, and release. `pack` writes both builds, and a host on N loads the first and a host on N+1 the second. Drop `netN.0` once you no longer want to serve hosts on that runtime. A host still on it then refuses the release as needing a newer .NET runtime and keeps the version it runs. The templates write `<TargetFrameworks>` and carry no pin of `Microsoft.Extensions.Logging.Abstractions`, because the framework reference of `Reeve.PluginAbstractions` provides it at each framework's own version. If a dependency pulls a newer one than a framework provides, `pack` names that package and you drop it or pin it for that framework.

## Factory, registration and lifecycle

An assembly that declares factories but no registration contributes nothing: `reeve-plugindev declare` writes a section
without a factory, and the install is refused as `nothing_declared` when the section holds no part either. A factory
reaches the host only through a registration. An assembly with no factory types at all is unaffected, so a block-only or
trigger-only plugin ships its own registration kind and installs normally.

The factory declares the plugin type id, display name, description, category and the flat configuration schema, and creates instances given the instance id, the persisted configuration and the host facade.

```csharp
public sealed class MyPluginFactory : IPluginFactory
{
    public string PluginTypeId => "acme.thermostat";
    public string DisplayName  => "Acme Thermostat";
    public string Description  => "Controls Acme thermostats over the local network.";
    public PluginCategory Category => PluginCategory.InputOutput;

    public IReadOnlyCollection<PluginConfigField> ConfigurationSchema =>
    [
        new("Host",   "Hostname", PluginConfigFieldType.Text,     Required: true, Sensitive: false, DefaultValue: null, Description: null),
        new("ApiKey", "API key",  PluginConfigFieldType.Password, Required: true, Sensitive: true,  DefaultValue: null, Description: null),
    ];

    public IReevePlugin Create(Guid instanceId,
                               IReadOnlyDictionary<string, string> config,
                               IPluginHostServices host) => new MyPlugin(instanceId, config, host);
}
```

Declare `PluginTypeId` as a string literal or a `const`. `reeve-plugindev validate` compares it with the manifest's `pluginTypeId`, case-insensitively, and refuses a mismatch with `preflight_type_mismatch`. A computed value or an auto-property initialiser cannot be read without running the plugin, so the tool skips the comparison and logs that it did. The host refuses a mismatch when the instance starts.

Field types are text, integer, boolean, password, large text and select. Mark every secret `Sensitive`: sensitive values are encrypted at rest, masked in logs and decrypted when read back. The host withholds schema-declared sensitive fields from the guest config view. A field whose stored value is an encrypted envelope is sensitive even when this replica does not know the plugin type. It is masked on read, redacted in diagnostics, kept by a save that returns the mask, and withheld from the guest.

Implement start, stop, health and async disposal. **`StartAsync` must observe its cancellation token.** The host cancels it when an operator's edit restarts the instance, when the instance is stopped and when the host shuts down. A start that honours it returns promptly and the host discards it. One that ignores it keeps the instance's lifecycle busy until it returns, or for at most 30 s, after which the host abandons the call and faults the instance. `StopAsync` and `DisposeAsync` share one 30 s deadline the same way. At the deadline the host cancels the call's token, and it disposes the plugin only after the abandoned call returns. A call that never returns keeps that copy and everything it holds (ports, serial or radio adapters, MQTT client ids) until the backend restarts, and the instance cannot be started again until then. Pass the token to every connection attempt and await, and do not start background work after it fires.

| Health status | Meaning |
|---|---|
| `Healthy` | Running normally. On a multi-replica deployment a non-owning follower is healthy with a follower annotation. |
| `Degraded` | Running with reduced function: reconnecting, one facet missing. |
| `Unhealthy` | A known error the operator can act on. |
| `NotConfigured` | Required configuration is missing. |
| `Unknown` | Registered but not running. |
| `Faulted` | Host-set only. Threw during start. |

### Serializing your own types

Every reflection-based `System.Text.Json` call on one of your types caches that type in the pool process, outside your
load context. That covers `JsonSerializer.Serialize(value)` and `Deserialize<T>`, the `System.Net.Http.Json` helpers
(`GetFromJsonAsync`, `PostAsJsonAsync`, `ReadFromJsonAsync`), options you create yourself, and the pool serializing an
object of your type that you handed a host service as audit or issue metadata. A cached type keeps your load context,
and every assembly in it, loaded. The pool clears these caches when it retires your load context, so a stop, a reload
and an update can unload your code ([the plugin
host](../architecture/plugins.md#the-pool-releases-the-json-serializers-type-caches-when-native-plugin-code-ends)). Two
habits keep that working:

- **Prefer a source-generated `JsonSerializerContext` for your own types.** Generated metadata lives in your assembly and never enters the process caches, so there is nothing to release. Pass `MyJson.Default.MyRecord` to `JsonSerializer`, to the `System.Net.Http.Json` overloads that take a `JsonTypeInfo<T>`, and to the host seams that accept one ([JSON source generation](json-source-generation.md)).
- **Serialize nothing after `DisposeAsync` returns.** A task that outlives the instance and serializes one of your types caches it again after the pool's release. A type cached again after the release is dropped at the pool's next context retirement, or when the process ends, and your context stays loaded until then.

The pool releases `System.Text.Json` only. A library that caches your types in static state outside your load context, in the framework or in an assembly the pool shares with you, keeps your context loaded until the pool process ends. A library you ship in your own artifact loads into your context and unloads with it.

### HTTP endpoints

A plugin serves HTTP by implementing `IHttpEndpointPlugin` on the plugin instance and requesting the `http.endpoints` permission. The host serves `api/plugins/{pluginTypeId}/{**rest}` for `GET`, `POST`, `PUT`, `PATCH`, `DELETE`, `HEAD` and `OPTIONS`, to callers that hold `integrations.manage`, and passes each request to `HandleRequestAsync` as an `HttpEndpointRequest`:

- `Path` is the part after the prefix, and `Query` the query string without its `?`.
- `Headers` carries only `Accept`, `Accept-Language`, `Accept-Encoding`, `Content-Type`, `Content-Length`, `User-Agent` and `X-Request-Id`. The caller's credentials never reach the plugin.
- `Body` is the request body as text, or null when there is none.

The answer is the `HttpEndpointResponse` the handler returns. A status of 0 or below answers 200. Only content and caching headers reach the client, and every response carries `X-Content-Type-Options: nosniff` and `Content-Security-Policy: sandbox`, so a served page runs no script. A handler that throws answers 500, and the exception does not reach the client. The host waits for the acknowledgement of the request's writes as it does for its own routes.

A request reaches a running instance of the type whose grant includes `http.endpoints`. Without one the path answers 404. Which instance answers when several run is not defined, so serve what belongs to the plugin type rather than to one instance.

## Using the host facade

Fetch a gated capability from the bag and degrade when it is absent. Never catch an exception to discover a denial. The baseline capabilities are always present and need no declaration: logger, audit sink, own-device event sink, private memory cache, issue registry, instance-scoped data protector, replica id and connection-ownership lease.

`IOutputPluginLocator` is present in every facade and returns only the running output instances of your own plugin type:
the instance's type, or the type your manifest declares for a type-level part such as an alert subscriber, that run in
your own pool process. A second plugin type exported from the same assembly is another type and is not returned, and the
parts of an assembly installed without a manifest belong to its file name, so their locator returns nothing. To reach
another plugin type, use `IPeerPluginInvoke`, which the `plugins.invoke` grant gates.

The locator returns the running instances themselves, which live in the same pool process as your
subscriber but in another load context: use them inside the delivery that located them and do not keep them, and
cross to them only through SDK interfaces such as `INotificationSink`, never by casting to a type of your own assembly.
An instance pinned to another version of the type is returned too; to pick instances by class, compare
`GetType().FullName`. The locator does not check whether the replica is eligible, so on
a fenced replica it still returns the instances that run in its pool. An operator can move a plugin type to another pool
while it runs, and each instance moves on its own lane, so until every instance has moved the locator of an instance in
one pool does not return the instances of the type that are still in the other; a plugin that needs every output of its
type reads the locator again at its next delivery.

`IHostTlsTrust` is also baseline. A plugin that opens its own TLS connection passes its `ValidationCallback` (or `IsTrusted`, for a client that takes a predicate), so the connection trusts the system roots and then the operator's `Tls__TrustedCaCertificates` list. A wrong host name is never rescued by the list. The `http.outbound` client already applies it.

### Connection ownership

Take a lease from `IPluginConnectionOwnership` before you open a long-lived connection to a resource, and dispose it when the connection closes.

A `null` lease means "not now", never "never": a peer owns the resource, or this replica is not serving (starting, fenced or draining). An exception from `TryAcquireAsync` is transient as well, because the mutex lets a database error propagate. A plugin retries on a bounded interval, and again after `Lost` fires or its connection is evicted. The host starts your instance only after the replica first serves, but a fence or a drain later on refuses leases again, and `Lost` fires then. Close the connection first, dispose the lease, and go back to acquiring. The connection and the retry loop belong to the plugin, and the host does not call you when a lease becomes free.

A native plugin has one copy, so a command or resync normally reaches the instance that holds the lease: a request that
lands on another replica is forwarded to the host of the pool. It can reach an instance that does not hold the lease
while two processes run the plugin at once, as when a pool is replaced or moved. Pass it to the holder instead of
opening a second connection:

```csharp
public Task SendDeviceCommandAsync(string deviceSourceId, DeviceCommand command, CancellationToken ct) =>
    lease is not null
        ? SendOverMyConnectionAsync(deviceSourceId, command, ct)
        : ownership.SendDeviceCommandToHolderAsync(LeaseResourceFor(deviceSourceId), deviceSourceId, command, ct);
```

`SendDeviceCommandToHolderAsync` (typed and raw) and `TriggerResyncOnHolderAsync` look up the replica that holds the lease on the resource id, send it the call, and run your own instance's `IInputPlugin` method there. The plugin type and instance are the caller's own, so a plugin reaches only its own instance's leases. When the calling replica holds the lease itself, the call runs locally without a hop and the plugin's own exception comes back unchanged. Otherwise the outcome is one of these exceptions:

| Exception | Meaning | Retry |
|---|---|---|
| `PluginHolderUnavailableException` (`Reason`: `NoHolder`, `NotTaken`, `HolderMoved`, `AlreadyForwarded`) | The call ran nowhere | Safe, also for a command that is not idempotent |
| `PluginHolderCallUnconfirmedException` | The holder may have run it (no answer in time, the relay failed, or the answer could not be read) | Only an idempotent command |
| `PluginHolderCallFailedException` (`ReasonCode`: `not-supported`, `invalid-argument`, `timeout`, `forwarded-again`, `error`) | The holder answered with a failure: your plugin threw there, or the holder failed while handling it | As for a local failure |
| `OperationCanceledException` | Your token was cancelled. The call may have run | Only an idempotent command |

`PluginHolderCallUnconfirmedException` derives from `TimeoutException`, so a command log that records timeouts records an unconfirmed forward as timed out, not failed. No message text crosses replicas: the holder logs the plugin's exception and answers its reason code. The call does not wait for a new holder, so a button press during a failover fails at once. A holder that cannot read the call, because it carries a field or value that holder's host does not know, does not take it, and the call fails as `NotTaken`. The answer budget is the workload gateway's command timeout, `Workloads:Gateway:CommandTimeoutSeconds`, capped at `Cluster:ActionTimeBudget` minus 2 s.

**One hop per async flow.** While the holder runs a forwarded call, any holder member called on the same async flow throws `PluginHolderUnavailableException` with `AlreadyForwarded`. The mark flows with the async context, so work your plugin starts during a forwarded call (a `Task.Run`, a timer, a cancellation callback) inherits it. Start such work from your own loops, not from inside the command. Work handed to a loop that was already running does not carry the mark, so a connection worker that forwards a queued command again sends a second hop. Forward only from the method the host called. When your own method calls a holder member after it already acted, an `AlreadyForwarded` refusal does not mean nothing ran.

A pooled plugin, which is every native plugin, takes the same lease and gets the same behaviour: `TryAcquireAsync`,
`Lost` and `DisposeAsync` work as above, and the holder members run your own method on the replica that holds the lease.
The differences are these:

- A holder call that another replica's pool ran fails with a reason code: your exception does not cross, only its code
  (`not-supported`, `invalid-argument`, `timeout`, `forwarded-again`, `error`) in `PluginHolderCallFailedException`. A
  holder call that waits longer than 45 s in your own pool is a `PluginHolderCallUnconfirmedException`.
- A holder member called inside a call that was forwarded to you throws `PluginHolderUnavailableException` with
  `AlreadyForwarded`, and your pool refuses it without a call.
- `TryAcquireAsync` throws `InvalidOperationException` until the instance has been created, so a factory or constructor cannot take a lease; take it from `StartAsync` on, or from a feed handler, which runs only once the instance is live. A lease taken before the instance is published could not be told that it is lost. Subscribing to a state feed in the constructor is allowed.
- One instance holds at most 256 leases. The acquire after that throws `InvalidOperationException`, as every reached per-instance limit does (see [limits](#limits-of-a-pooled-instance)). Dispose a lease you no longer need.
- `IsStillOwnedAsync` is a check against a deadline your pool keeps, never a call. It answers false as soon as the loss
  is known and when the deadline has passed, which is at most the mutex's remaining validity after the last time the
  backend confirmed the lease. The pool learns of a renewal at its next check, up to 5 s later, and counts its deadline
  from the moment it asked, so a lease tolerates few missed renewals. With the default mutex timing
  (`ClusterMutex:TimeToLive` 30 s, `RenewInterval` 10 s, `Cluster:SafetyMargin` 3 s as the Helm chart sets it) the mutex
  is still valid 17 s after a renewal interval, and the host refuses to start when that validity is
  under 12 s.
- Close the connection when `Lost` fires. The pool runtime acknowledges the loss notice by itself, whatever your plugin
  does with `Lost`. A pool that is stuck or paused and cannot acknowledge it within 2 s is abandoned: the backend ends
  its session, and every instance in it restarts when the pool connects again.

A change of `Views`, `NavigationEntries` or `InstanceActionFlows` shows one page load late: the backend
answers the last list it read and refreshes it in the background. A getter among them that throws leaves its list out
until it answers again. `ProviderType`, `OnboardingKind` and `DisplayName` are read once when the instance is created,
so a later change of them is not seen until the instance restarts.

`BuildViewAsync` of the views and of the diagnostics view, `CollectAsync` of `IPluginDiagnostics`,
`DescribeSourceRemoval` and `OnSourcesRemovedAsync` run in your pool, called by the backend. A value that `CollectAsync`
returns crosses as JSON: a value JSON cannot write fails the collection with a message
that names its key, and an answer that does not fit into one call (about a mebibyte) is discarded with a too-large
marker, without its size. `DescribeSourceRemoval` is called from your pool, so it may read your own state,
and it is abandoned after 2 s. While the pool restarts a view is dropped, the diagnostics show the error
marker and a removal shows no notice, and its delivery is logged as failed and never retried.

Its `IPluginDrainable` works in a pool (see [limits of a pooled instance](#limits-of-a-pooled-instance)), and so do its
`IAdapterTelemetryIngestor` and `IAdapterDataFrameIngestor`, whose calls each end after 30 s there (see
[adapter frames](#adapter-frames-and-observation)). So do its `IAdapterObservationConsumer` and
`IAdapterObservationCheckpointSource` (see [opting in](#opting-in-iadapterobservationconsumer) and
[checkpoints](#checkpoints-iadapterobservationcheckpointsource)). Its `ICameraWebRtcSource`, `ICameraMediaSource` and
`ICameraPlaneIngestSource` work, but each read ends after 10 s, and so
does `CanNegotiateAsync`; an open and a send of a WebRTC session end after 30 s and its close after 10 s (see [limits of
a pooled instance](#limits-of-a-pooled-instance)). A signal you raise before `OpenWebRtcSessionAsync` returns reaches
the viewer only when the open returns a session: the host hands nothing of a refused or failed open to the viewer. When
the pool is lost the viewer of each open session is sent one `End` signal with the reason `Unknown`. The alert
subscribers are described by the pool and each runs in a type scope of the
pool, built from the host services, a logger factory and a logger only. The bus queues an alert for it instead of
awaiting the subscriber, so `PublishAsync` has returned before the subscriber ran, order per subscriber is kept, and an
alert is lost when no pool replica is published within 30 seconds of its turn, 64 alerts already wait or the slot is
replaced while they wait. Its trigger types
are registered in the backend from the pool's description, under the rule that the id of a trigger type is its plugin's
own (see [Triggers](../reference/automation-and-workflows.md#triggers)), and its triggers (see [triggers of a pooled
type](#triggers-of-a-pooled-type)), workflow blocks (see [blocks of a pooled type](#blocks-of-a-pooled-type)),
configuration flows, repair flows and instance action flows run in the pool. A flow step sees the host
services of the plugin except the ones that belong to an instance (see "Multi-step configuration"); an action step's
audit sink, logger, issue registry, data protector and own-device event sink are its instance's. Keep long-lived
connections in the instance.

### Reporting plugin issues

`RaiseIssueAsync(code, severity, message, ...)` and `ClearIssueAsync(code, ...)` report one issue per plugin instance and code. Use `IssueReport` to scope an issue to a device or node and attach a documentation link. The subject becomes part of the alert's identity, so clear the same subject with `ClearIssueAsync(code, subject, cancellationToken)`. A code the host maps to a core alert kind (such as `plugin.secret_unreadable`, `plugin.roll_incomplete` or `workload.diagnostic`) has a fixed identity: a non-blank subject on it, raised or cleared, throws `ArgumentException`. A `DocsUrl` must be an absolute HTTPS URL, and other links are rejected with `ArgumentException`.

```csharp
await context.HostServices.IssueRegistry.RaiseIssueAsync(
    new IssueReport
    {
        Code = "node_unavailable",
        Severity = IssueSeverity.Error,
        Message = "Node is unavailable.",
        Subject = nodeId,
        DocsUrl = "https://docs.example.test/node-unavailable",
    }, cancellationToken);
await context.HostServices.IssueRegistry.ClearIssueAsync("node_unavailable", nodeId, cancellationToken);
```

### Replica id, cache and released resources

The replica id names the backend replica that hosts your pool. It is stable for that backend process's lifetime and
changes when the pool moves to another backend. Set `REPLICA_ID` (typically the pod name) if you want to recognise it in
logs. It is not your plugin instance id, which reaches you as the `instanceId` argument of `Create` and stays the same
wherever the pool runs. Tell processes apart with the replica id, and use the instance id for anything that must agree
across moves, such as a shared-subscription group name.

Each private memory cache holds at most `Plugins:CacheMaxEntries` entries (10,000 by default). The limit applies to each
cache separately: an instance has one, and a plugin that runs in a pool also has one per open scope of its type. An
entry that states no `Size` counts as 1. Set `Size` to count an entry as more, in the same unit. A `Set` past the limit
stores nothing and a later read is a miss, so treat the cache as a hint, never as the only copy.

The host releases the cache, the HTTP handler behind the clients you were vended, MQTT connections and device-state feed
subscriptions when the instance stops and when a config-flow or action-flow step's `SubmitAsync` returns. Never keep any
of those past that call, including from a background task you start. The audit sink, logger, issue registry, data
protector and own-device event sink hold nothing to release and stay usable, so a background run may keep writing audit
rows through `context.HostServices.AuditSink`. In a [plugin pool](../operations/plugin-pools.md) these five come from
the running instance for an action-flow step, so they last as long as the instance. A config-flow step there has no
instance behind it, so all of its host services end when its `SubmitAsync` returns: write the audit rows and logs of a
config flow before the step returns. A client you were vended also stops working once its facade is released, for
instance after a grant change rebuilds it.

The facade has no service provider, scope factory, raw data-protection provider, raw HTTP client factory or raw distributed-cache connection. Outbound HTTP goes through the vended, allowlisted client. The distributed cache is a narrow surface with a per-instance key namespace, string values and bounded expiry, and no compare-and-swap, so do not build a leader election on it.

### Reporting device state

The framework stamps every write with its own clock, so you do not have to order or space out calls. Two things are worth knowing.

**Timestamps.** The canonical device's own last-update timestamp is observation metadata, not a write clock. It drives freshness labelling, orders current state across replicas, and decides the telemetry row a reading becomes. Every replica that hears one reading must pass the same time, so each derives the same row.

- Pass the device's own clock when the producer sends one.
- Pass the receipt time only for single-delivery ingest, where exactly one replica hears each message (a lease-gated subscription, a connection only the lease holder opens, a shared subscription). A relayed reading, such as a BLE advertisement a proxy forwards, is timed when the host received the relay, never when the peripheral broadcast, so it needs that same guarantee.
- Never stamp a replica's clock on a broadcast path. Each replica would pass a different time for the same message and store its own row. Leave it null there, and the host claims the copy across replicas.
- A WASM plugin that reports devices sets `lastUpdateUtc` only from the device's own clock. Omit it otherwise, and the key is built from the canonical values, so what the plugin emits must depend on the inbound request alone.

**Ordering.** State updates are buffered and availability is written immediately, so an availability verdict can reach the database before the state update it accompanied. Both land, and the order is unspecified.

**Reported keys.** `CanonicalDevice.ReportedKeys` (init-only) carries the canonical capability keys the arriving message carried, as opposed to values your driver re-sends from its cache (a merged device's other topics, a connect dump, a heartbeat). It decides one thing: a metric a DeltaUsage meter sums is stored even when equal to the last one, but only when the message reported it. Leave it null and every series is change-only, so equal consecutive deltas are one row. It is ingest metadata, never saved and never sent to a client. A broker replay reports nothing: `MqttInboundMessage.Retain` is true for a retained delivery, and the initial state a source dumps on connect or reconnect is the same re-sent cache, so name no keys for either. The WASM `device-emit-state` import carries no reported keys, so every summed series a WASM plugin reports stays change-only.

**Availability.** A state update already implies online. If a device is reachable but has nothing new to say, publish state and leave availability alone. Report offline only when the source cannot be reached.

**Session plugins.** A session plugin's devices go Offline when its session is gone. A workload that declares `health.mode: adapter-session` means the host records every device of the instance Offline once the session has been absent for 180 s. Only your driver's reports lift that, or a start of the plugin while the session is up for the devices that session has reported. The snapshot you send on every connect must therefore report each device you know, from a real read, and a device you leave out stays Offline until you report it. Only a discovery or a health write in the current session counts as reported. A state-only report that changes no health does not, so that device stays Offline after a start until its next report. Report a device's health only from the session: a report made while it is absent clears the mark and the host sets it again on its next tick.

**State feed.**
- Each handler you subscribe to the device-state or typed-state feed of `IDeviceReadAccess` gets its own queue of 256 snapshots and runs off the host's ingest path, one snapshot at a time, each device source's in order. When a handler falls behind and its queue is full, a newer snapshot of a device source replaces the one of that source still queued, so the handler loses only intermediate states, never a source's latest. The host logs a warning about it at most once a minute. The queue is bounded by count, not by size, and past 256 it holds at most one snapshot per device source. The token a handler receives is cancelled when its subscription is released. A plugin subscribed to both feeds gets no ordering between them.
- On a cluster, the feeds of a plugin that has one copy (a native plugin, see [adapter frames and
  observation](#adapter-frames-and-observation)) carry the states every backend ingests, not only those of the backend
  that hosts its pool. The typed feed does not deliver a state older than one it has already delivered for that source,
  except just after a source moves between backends: a state from another backend can then arrive after a newer local
  one, and the source's next change corrects it. The plain feed has no version, so a state can arrive more than once and
  out of order, and the last value your handler got can be older than the stored one until the source's next change:
  read the current state through `IDeviceReadAccess` when order matters. A state published while Redis was interrupted
  is lost, and the source's next change corrects it. A new subscription sees the states other backends ingest after one
  or two status intervals, and the first states of a device that is new to the fleet reach it only once the backend
  hosting the pool has applied the device. See [the state feed of a plugin with one
  copy](../operations/running-multiple-replicas.md#the-state-feed-of-a-plugin-with-one-copy).
- The typed snapshot pushed to consumers of the state feed is a flat camelCase property map whose key names are a frozen contract: `state` for gang index 0 and `state_l{index+1}` beyond it, following the Zigbee2MQTT convention. Nothing type-checks them, so a rename breaks every consumer silently. Unmapped properties fill the gaps, re-typed to their declared JSON value kind and never overwriting a key a typed arm already set.

### Reporting camera motion

Motion on a camera is an event, not a state, and the host decides when a stretch of it starts and ends. Send `camera.motionDetected` (`DeviceEventTypeTokens.CameraMotionDetected`) through `DeviceEvents.DeviceEventOccurredAsync` when motion starts and again at least every `CameraMotionReporting.RepeatEvery` (2 s) while it lasts. When it ends, or when you can no longer tell (your detector stopped, your broker dropped, you are shutting down), stop sending. There is no "cleared" event. The camera's motion ends `CameraMotionReporting.Hold` (6 s) after the last heartbeat from any source, which tolerates two lost repeats.

- A plugin that does not own the camera sends it through `devices.events.write`, like any other detection. Nothing reads which plugin sent it, and heartbeats from several sources extend one stretch.
- Only a device of type `Camera` accepts it. A heartbeat is never published or stored. It goes to the host's motion gate.
- `camera.motionStarted` and `camera.motionStopped` are the host's alone, one pair per stretch with the stretch id as `EventId`. Both event paths refuse them from a plugin. Automations, the camera's history, the dashboard badge and the baby monitor follow them.
- Pass the time the detector saw the motion as the observed-at when you have one. A heartbeat more than the hold behind its arrival is dropped.
- The camera's owner state `camera.motion` stays what the owner says. A camera whose plugin reports motion as state needs no heartbeat code, because the host turns that state into heartbeats through the host adapter.
- Heartbeats are dropped while Redis is unreachable, so no camera has motion then.

## Write as if the plugin ran in its own process

A native plugin runs in a pool process apart from the backend, the workload of a `plugin-pool` application that Reeve
deploys through its workload provider ([plugin pools](../operations/plugin-pools.md)). The code does not share a process with the host, and it has one copy: the instance runs in the pool
at the pool's host, the backend replica that holds the pool's session, and nowhere else.
The unit is one package. Every instance of the package and its type-level parts (trigger and workflow-block
registrations, alert subscribers, config, repair and action flows) share it, and nothing else is guaranteed to share
it, neither the host nor another package. Do not rely on static state either way: an instance runs in a load context of
its own, while the type-level parts of one assembly share a type context. Keep shared state behind the host facade or in
your storage.

What a plugin notices in a pool:

- **Static state.** Never shared with the backend. The framework's statics are the pool process's, shared with the other
  plugins of the pool; a static field of your own assembly is per load context.
- **Working directory.** The working directory is the pool host's, so a relative path resolves there and not where the
  backend runs. Use a path the host services or your configuration give you.
- **The assembly's directory.** Write nothing in the directory of your build, in any pool: no cache, no log, no native
  library unpacked at first use. The host offers a plugin no directory to write to. What it would have kept in a file
  goes into `IObjectStorageAccess`, which keeps objects by key and is handed over with the `storage` permission, or
  into `IPluginDistributedCache`, which keeps a string value by key for the time you give, at most 30 days, and is
  handed over with the `cache` permission. A native library belongs in the build's own files, where it is listed. The
  rule is the platform's and binds every plugin in every pool; what a pool does about a file written there, and what it
  does not detect, is in [known
  limitations](../architecture/security/known-limitations.md#a-native-plugin-is-not-contained).
- **Environment.** A plugin in a pool sees the environment of the pool's container, including the variable that may
  hold the pool's credential, `LD_LIBRARY_PATH` and every `DOTNET_` variable. Take configuration from the plugin's own
  settings, not from the environment.
- **Machine name.** `Environment.MachineName` is the machine name of the pool's container.
- **Memory.** A pool has the memory limit of its own container, so a leak in a pooled plugin ends the pool and not a
  backend replica.
- **Metrics.** A `Meter` you create is collected from the pool ([how the pool collects your
  meter](#how-the-pool-collects-your-meter)).
- **Traces.** The pool exports no span: a call through the vended client is a log line, and an `Activity` your code
  starts is not exported.
- **Isolation.** The pool process is the unit of isolation, not the instance. The backend authenticates the pool, so any
  instance in it can name any other instance of the same pool on a `host.*` call, which includes reading its tokens and
  configuration, using its egress grant, taking its leases and setting its OAuth refresh context, within that instance's
  grant. Do not rely on another type in the pool being unable to reach your instance: the native types assigned to one
  pool share it, and no configuration separates two pooled types of one pool from each other.
- The client `IHttpEgress.CreateHttpClient` vends in the pool process reaches the network through the backend's SOCKS5
  proxy and applies the same grant and address rules. A host outside the grant is a `PluginEgressNotAllowedException`,
  thrown before any connection is made. A closed address, a name that does not resolve and a refused connection are an
  `HttpRequestException` whose inner exception is the HTTP client's SOCKS failure; do not depend on the type or text of
  the inner exception. A target that does not answer within the connect timeout is an `OperationCanceledException` whose
  inner exception is a `TimeoutException`, in every pool: the client's own connect timeout has the proxy's value and
  starts first. Catch both. `PluginHttpClientOptions.Timeout` ends a request as it does for any `HttpClient`. A request
  the backend cannot be asked about is an `HttpRequestException` too, with the failure as its inner exception, and the
  request is not remembered. The backend's yes for a host and port is remembered while the instance runs. A `Host`
  header you set changes the TLS host name, and with it which certificate pin applies; the connection and the grant
  check always follow the request URI. Your own sockets and clients bypass the proxy
  ([egress of a pooled plugin](../architecture/security/network-egress.md#egress-of-a-pooled-plugin)).
- `IObjectStorageAccess` carries objects larger than one call, with these properties:
  - The stream `OpenReadAsync` returns is forward-only: it reports its `Length` and its `Position`, and `Seek` throws `NotSupportedException`.
  - The host loads the whole object into memory before the first byte arrives, so opening a read can take a while and
    throws `TimeoutException` after 2 minutes. An object of more than about 2 GiB cannot be read.
  - The host closes a stream, an upload or a key listing that you have not used for 2 minutes, and the next use throws `IOException`, as does one made after the instance was restarted. Every read of a stream fails only with `IOException`, the first failing read included, or with your own cancellation; the synchronous `Read` waits for the next chunk for at most the deadline of a call. The 2 minutes count the time between your calls: the pool makes one call per chunk of at most 256 KiB read or written (a slow upload sends smaller chunks) and one per 500 keys listed. A reader that takes longer than 2 minutes to consume one chunk, or a consumer that takes longer than 2 minutes per page of a listing, finds it closed. An upload sends what it has once a read returns 30 seconds or more after its last chunk, so a slow source is fine as long as no single read of it blocks for more than about 90 seconds (2 minutes less the 30-second interval). A read you cancel leaves its stream unusable: later reads throw `IOException`.
  - An instance has at most 64 open streams, listings and feed subscriptions in all and at most 4 uploads running at once, and the one beyond the limit throws `IOException` from the storage. The instances of one pool replica together have at most 16 uploads open, and the seventeenth throws `IOException` too; the inner exception names the limit reached (`uploads` for your own count, `replica-uploads` for the pool replica's). An upload that is still open 15 minutes after it was opened is closed however steadily you feed it: the next chunk throws `IOException` and nothing is stored, so split a longer transfer into several objects. `PutStreamAsync` of any size, and `PutBytesAsync` of more than 256 KiB, are uploads and can throw `IOException`. Read a stream to its end or dispose it, finish or cancel an upload, and enumerate a listing to its end or leave the loop.
  - An object over the storage's size cap throws `ArgumentException`, at the start of an upload when its size hint
    exceeds the cap and otherwise at a chunk or at the end of the upload.
  - An upload that fails, is cancelled or is cut off (its instance stops, its pool is lost) before its last bytes reached the storage stores nothing. Every backend stores a put only when its source has ended, so a source that is aborted, idle for 2 minutes or open for 15 minutes after its last byte also stores nothing and leaves an object that was there before. On the S3 backend a source that does not match a non-zero size hint fails a put that is not sensitive and stores nothing, while the filesystem and database backends, and a sensitive put on any backend, store the source at its real length, so pass the exact length or none. Once the end of the stream has been handed to the storage, a commit that was cancelled or ran out of its budget may or may not have been stored: read the key before you retry.
  - A migration in progress and an unavailable backend keep `ObjectStorageMigrationInProgressException` and `ObjectStorageUnavailableException`. Any other failure of the storage backend arrives as an exception of a type the SDK does not expose, so catch `Exception` where you need to survive it.
- The handlers of the device state and typed state feeds have these properties:
  - A handler has 30 seconds per snapshot. Honour its token: when the deadline passes the token is cancelled and that update is dropped. A handler that ignores its token may still be running when the next snapshot arrives, so it must be safe to run concurrently with itself.
  - An instance has at most 8 feed subscriptions. `Subscribe` blocks on a call to the host and can throw `InvalidOperationException` (the limit, see [limits](#limits-of-a-pooled-instance)) or `TimeoutException`. Unsubscribing one handler and at once subscribing another at the limit can be refused: retry.
  - A state that does not fit into one frame (1 MiB) after JSON escaping, from about 170 KiB of state, is dropped with a warning.
  - A handler may be subscribed in the constructor, but an update published before the instance has been created is dropped, so the first update it sees can follow `StartAsync`.
- Values in `object?` bags are JSON-shaped: a string, a boolean, a number, null or a `JsonElement`. That covers flow answers and `ConfigFlowResult.Finish`, trigger fire payloads, audit and issue metadata, diagnostics, discovery metadata and adapter message properties. The host already hands flow answers over as a string or a `JsonElement`, never as the CLR type a step's field suggests.
- Only the SDK's own subtypes cross. Report `CanonicalDevice` and `TypedDiscoveredDevice` through the records `Reeve.Contracts` and the SDK define, never a subclass of your own. The host drops a state whose `CanonicalDevice` is not a `Reeve.Contracts` type and logs why. A discovered device of an unknown subtype is stored as `Unknown`.
- A discovered device carries every feature its record requires, such as a light's `State`, a cover's `Position` or a lock's `LockState`. The host refuses a discovery that leaves one null, names the missing capability key in the error, and stores nothing for that device.
- A completed `IDeviceEventSink` call means accepted, not stored. A state change completes once the host has buffered it. The host applies one source's states in order and, under ingest pressure, keeps the latest and may drop the ones before it. The other calls complete once applied today, but do not depend on that.

### Limits of a pooled instance

A pooled instance holds at most 64 handles in all (streams, listings, feed subscriptions and WebRTC sessions), 4
uploads, 8 feed subscriptions, 48 WebRTC sessions and 256 connection leases. The call that would exceed one of them is
refused with one failure whatever the resource: an `InvalidOperationException` whose message names the resource
(`handles`, `uploads`, `subscriptions` or `leases`) and the limit. The session you are asked to open beyond the 48, or
beyond the 64 handles, is not a failure of yours: the viewer is told your camera is out of resources, and
`OpenWebRtcSessionAsync` is not called. The sessions the media plane holds for a host-negotiated camera count among the
48. An object storage operation reports a reached limit as `IOException` with the `InvalidOperationException` as the
inner exception. Release what you no longer use and retry. The instances of one pool replica together also hold at most
16 uploads, and an upload beyond that is refused the same way with the resource `replica-uploads` and the limit 16. That
count is not your own, so releasing what you no longer use does not help: retry later. These limits are the only ones
refused this way.

A frame call of `IAdapterTelemetryIngestor` or `IAdapterDataFrameIngestor` ends after 30 s and the backend
cancels the token you were given. The frame is dropped and the
failure is logged, as one that throws is, and the adapter session stays open. The gateway's own bound on a stalled
dispatch closes a session only when one envelope's dispatch outlasts it, for example a snapshot whose frames each wait
their 30 s. Each frame call that waits holds one of the instance's 16 places until it answers or its 30 s end, one per
adapter session, so a plugin that hangs in its ingest with many adapter sessions delays its own commands by up to 30 s.
An observation and a gap notice hold a place the same way, for up to 30 s, and a checkpoint call for up to the handover
drain timeout plus 10 s, at least 30 s. The payload of a data frame crosses as a string and must fit one 1 MiB call once
JSON has escaped it: a frame that does not is refused before it reaches you and dropped the same way. The backend's
proxy escapes the payload when it writes the call: a quotation mark and each of the HTML-sensitive characters `<`, `>`,
`&` and `'` grow sixfold under the default encoder, and non-ASCII characters grow by less, so the practical ceiling of a
JSON payload is well under 1 MiB.

`GetMediaOriginAsync`, `GetPlaneIngestAsync` and `CanNegotiateAsync` end after 10 s, and the open and each
send of a WebRTC session end after 30 s and its close after 10 s.
Return the camera's own address as the media origin, one that every backend of a cluster can reach: a backend that does not
host your pool reads the origin through the host and dials it itself, and refuses a loopback or link-local address (such as
`127.0.0.1` or `localhost`) with the failure `camera_origin_local`.
`RaiseAsync` of the sink you were given never waits for the viewer: it returns once the backend has queued the signal,
and a session with 256 signals waiting for its viewer drops the next ones. A restart of the pool ends every open
session, and the viewer of each is sent one `End` signal with the reason `Unknown`.

`RestoreStateAsync` ends after 30 s, and `CaptureStateAsync` ends at the
host's 5 s capture budget. The state is carried as text, so it must fit one 1 MiB call once encoded,
about three quarters of a mebibyte. A state beyond that fails the capture, and the reload goes on without state. A pool
that dies captures nothing, and the backend holds a state only between a capture and its restore, so after a pool
restart your instance starts without state. A capture or a restore holds one of the instance's places while it waits, as
a frame does.

Every call that has a deadline ends the backend's wait at that deadline, and so does the caller's
cancellation. The backend goes on while a member of your plugin that ignores its token keeps running in the pool, so it
can run concurrently with the next call of the same contract. The order and the non-concurrency the backend gives your
plugin, such as the frames of one adapter session one after the other, hold only for a plugin that
honours its token, so honour it in every member the pool calls, the state feed handlers above included.

A discovery scan (`DiscoverAsync`) and an HTTP endpoint request (`HandleRequestAsync`) end after 30 s, and
the backend cancels the token you were given. A scan that ends so
is audited as a failure of your provider and the next provider is scanned. The body of an HTTP endpoint request is at
most 512 KiB (in UTF-8) and is answered 413 beyond that without reaching you; a body under that limit that does not fit
one 1 MiB call once JSON has escaped it is answered 413 too. An answer you return must fit one 1 MiB call: a longer one
is discarded and the route answers 500. The metadata of a discovered candidate crosses as JSON, so a value JSON cannot
write fails the scan with a message that names its key. `GetContextAsync` and `CompleteOnboardingAsync` keep the bounds
of `Onboarding:Service` (5 s and 2 min by default) plus 10 s, and the context the host hands to
`CompleteOnboardingAsync` is the one `GetContextAsync` answered a moment before.

## Workflow blocks are actions

A plugin contributes action blocks only: a block with fixed input and output ports that runs once from its inputs to
its outputs. Branches, loops, Try/Catch, waits and sub-workflow calls are built into the host. A block factory declares
its id, display name, description, category, input and output ports and configuration schema, and may also say
`IsIdempotent` (a crash re-runs it) and `IsPrivileged` (a workflow holding it runs only for someone trusted with
privileged blocks). A port takes any registered type, a `Map<String,String>` port may carry `SecretValues`, and a
collection or map port is still one value.

A `Device` or `Room` input, a device subtype's included, arrives as the SDK's `DeviceRef` or `RoomRef`
(`Reeve.Contracts.Devices`, `Reeve.Contracts.Household`), and a `Scene` input as a `Guid`. A native plugin's block may
declare `HasDynamicPorts`: each node then lists its own ports with their types in the `InputPorts` and `OutputPorts`
configuration, and its inputs arrive in the shape of those types.

The host refuses a plugin block that declares any of these:

| Declaration | What it would need |
|---|---|
| `SubCanvasNames`, `OnlyDrivesItsSubCanvases` | Running the engine's sub-canvases from inside the block |
| `SupportsDeclaredOutputs`, `DeclaredOutputsCollect` | Ports the author declares per node and maps onto sub-canvases |
| `TypeParameters` | Ports whose type is decided per node |
| `HasDynamicPorts` in a WASM plugin | Ports whose list is decided per node, which only a native plugin's block may declare |
| `PortsAreResolvedElsewhere`, `RunsWorkflowFrom` | Ports belonging to another workflow, which the block runs |
| `CanSuspend` | Parking the run and being re-entered later |
| An `Expression<T>` port (also inside a collection) or a port with `ScopeVariables` | Evaluating engine expressions while the block runs |

The refusal covers that block alone. The plugin installs and loads, and its other blocks and plugin types register as
usual. The refused block is absent from the palette and from every run, the replica logs an Error naming the block and
every rule it breaks, and a live update's outcome lists it (`blocks swapped live, except …`). The same rule covers a
WASM block descriptor.

`ExecuteAsync` receives the inputs as values and returns the outputs. `context.HostServices` is the facade built from
the plugin's grant, as for an instance. `context.Services` resolves nothing, `context.SubCanvasExecutor` is absent, and
`context.Expressions.Evaluate` throws. A block cannot park the run: the suspension types live in `ReeveWorkflow.Core`,
which a plugin does not reference (see [what a plugin may reference](../reference/plugins.md#what-a-plugin-may-reference)).

### Blocks of a pooled type

The blocks of a native plugin run in the pool, and the backend registers them from the `declared` section of its
`reeve-plugin.json`. What you meet:

- The backend registers your blocks from the declaration packed with the release, so the blocks follow the installed
  version and a changed shape takes effect at once, without a restart.
- `context.Types` is empty, so return plain values of the port's CLR shape: a `string`, a `double`, a `long`, a `bool`,
  a `DateTimeOffset`, or a list or a dictionary of them.
- A port of a host type, a device for example, arrives as its JSON form: a scalar, or a `JsonElement` for an object or
  an array.
- A whole number returned on a `Number` port is accepted.
- Inputs and outputs each fit into one call of 1 MiB of JSON, and a node whose block exceeds it
  fails with `plugin-block-input-too-large` or `block-output-too-large` while nothing else is affected.
- At most 16 executions of one plugin's blocks run at once per replica and the wait counts toward the node's timeout.
  The executions of the blocks of all pooled plugins together take at most 32 of the 48 places that all calls of a
  replica share, so the instance calls of the replica keep their places however many block executions run long.
- The call has no deadline of its own, and the node's timeout cancels the token you are given, so a block that throws
  `OperationCanceledException` while its token is live fails the node as any other exception.
- A failure that is not coded, an `HttpRequestException` or a `TaskCanceledException` reaches the workflow as
  `PooledBlockException` with the original type name at the start of its message, so `_error.exceptionType` and the
  node-error metric name `PooledBlockException` and not your exception's type.
- A pool restart while a block runs fails the node with the retryable code `plugin-pool-lost`, and a node that retries
  runs again in a fresh scope once the pool is back.
- Each attempt gets a new block object, because each attempt is one call and the pool calls `Create()` of your factory
  for it, so a block that keeps state between retries in its own fields loses it.
- A plugin block cannot suspend a run, so a suspend exception it throws is an ordinary failure.
- A block's log lines reach the replica log through the logger it gets and carry no workflow execution or node scope
  property.
- A host call a block makes after its run ended is refused, because the run's host services end with the run and its
  binding can outlive it by up to 30 s.
- The executions of one run that belong to one pooled plugin's blocks share one binding with at most 64 open reveal
  handles, so a run with more than 64 concurrent executions of that plugin's blocks that each hold a sensitive input
  fails the extra ones with a non-retryable failure.
- A block that throws while its description is read keeps the whole plugin from starting, its instances included,
  because the pool describes the whole assembly at once.
- An install is not refused for a defective block of a pooled plugin: the plugin is installed, its blocks are refused
  when they are registered, and the replica log and the plugin's state name the block.
- One block whose shape is invalid, with a port type the platform does not know, an alias or a reserved name, keeps all
  blocks of the plugin out, while a block the block registry refuses, such as one that
  controls flow, or one whose input and output ports share a name, is refused alone.

A block of any native plugin whose grant holds `workflows.script-host` gets the script host from
`context.HostServices.TryGet<IScriptHostServices>()`. The plugin type `csharp-script` with the block `CSharpScript`
runs C# scripts through it. A plugin that shares a pool with such a plugin shares its process; the operator decides
which plugins share a pool:

- The id `CSharpScript` is given only to a block of the type `csharp-script` that declares `IsPrivileged`, only while
  C# scripting is switched on, and only when the built-in script block does not hold it.
- The script host is there only when the operator granted `workflows.script-host`, to any plugin type. Every call acts as the workflow
  owner and in the run's execution; you cannot name another user.
- `Time` is the backend's clock as it was when the backend issued the call, before any wait for a place, plus the time
  that has passed in the pool since the execution began. `Logger`
  is your scope's logger, and `CreateHttpClient` builds a client of your outbound egress, so it needs `http.outbound`. `GuardEgress` changes nothing in a pool, where the egress proxy guards
  every request.
- `TriggerWorkflowAsync` waits for the workflow without a deadline and throws the same `WorkflowStartRefusedException`,
  `WorkflowVersionRefusedException` and `WorkflowParkedException` as the built-in block, and refuses a cycle and a chain
  deeper than ten. A block of your type in the started workflow fails with `plugin-block-nested-places-taken` when all
  16 places of your type or all 32 block places the types share are taken.
- An execution forwarded from another backend to the backend that hosts your pool is served there as the same owner, in
  the same execution and on the same trigger chain, and a workflow it triggers runs on that backend. The forward's
  budget of five minutes bounds such an execution, the workflows it triggers included: at its end the scope ends, the
  triggered run is cancelled and the node fails with `plugin-block-forward-timeout`.

### Triggers of a pooled type

The triggers of a native plugin run in the pool: the backend registers their types from the `declared` section of its
`reeve-plugin.json` and arms each trigger in a scope of its own. What you meet:

- The `CancellationToken` your `StartAsync` receives lives until the trigger is stopped or its scope closes; it is
  cancelled before `StopAsync` is called.
- Your `ILogger` is the only host service of the scope: there is no facade, no egress gate and no other capability, as
  in a WASM trigger, and its category is `WorkflowTrigger.<plugin type id>`. A client your trigger builds itself reaches
  the network from the pool process, with the backend's network.
- The runner gives your `StartAsync` its usual 5 s, and they also cover the opening of your scope, so the
  first arm of your type on a new pool process, which verifies your assembly there and loads it, can run out of them and
  is tried again at the next pass. With no pool running the arm fails at once, and a pool that restarts has each of its
  triggers armed again with a new `Create` and `StartAsync`, without an alert while it comes back. A `StartAsync` that
  never returns is tried again at every pass and each try stays in the pool until it restarts.
- After a pool restart the old trigger's `StopAsync` is never called, because its process died, and the new trigger is
  created and started without it. Whatever your `StartAsync` registers elsewhere, such as a subscription at a remote
  service, must tolerate being registered a second time.
- A fire after the stop began is dropped and the call returns normally. Fires of one trigger reach the backend in the
  order you made them.
- A `DateTime` or `DateTimeOffset` value in a fire payload is dropped and logged at Warning naming the key, and the run
  it wakes carries no note of it. Send a date as an
  ISO string or a number. A date inside a nested object crosses as its ISO text.
- A number in a fire payload arrives in the backend as a 64-bit integer when it is one and as a `double` otherwise, and
  a payload fits one call of about a mebibyte of JSON.
- A fire that cannot be delivered, because the backend refused it, it is over the limit or its scope closed, is dropped
  and `FireAsync` returns normally with a Warning in the log, and only your own cancelled token is thrown on.
- A fire made after a start of the backend starts a run that is skipped, not queued, until the backend has finished
  registering the blocks, trigger types and alert subscribers of every pooled plugin, not only yours. A pooled plugin
  whose description failed is registered later and is not waited for.
- A trigger type id must be your plugin's own: an id that a built-in or WASM type or another plugin holds
  is refused for your plugin alone and its other trigger types are registered.
- An update of your plugin restarts its armed triggers on the new version at the next sync, without a restart of the
  backend, and an uninstall stops them.

### Alert subscribers of a pooled type

The alert subscribers of a native plugin run in the pool, each in a scope of its own
that the pool activates when the first alert reaches it. What you meet:

- Delivery is queued: `PublishAsync` returns before your subscriber ran, and the alerts of one subscriber reach it in
  the order they were raised.
- At most 64 alerts wait for one subscriber, and one delivery has 30 seconds.
- An alert raised before a pool replica is published waits for one, up to 30 seconds once it is next in line, and is
  dropped after that. An alert raised while the queue is full or while the subscriber is replaced does not reach it.
- An alert reaches your subscriber at most once: a delivery that was running when the pool died, one that threw and one
  that took longer than 30 seconds are not repeated.
- The constructor is chosen by `ActivatorUtilities`, from the host services, a logger factory and a logger, and both
  loggers write under the category of the alert bus whatever category your class asks for.
- A subscriber that is disposable is disposed when its slot is replaced or withdrawn.

## Adapter frames and observation

A plugin that runs a sidecar receives the sidecar's frames through two optional interfaces on the plugin object.

- `IAdapterDataFrameIngestor` claims the `DATA` kinds private to your plugin. Without it they are discarded. The sidecar sends them with the session client's `PublishAsync(payload, dataKind, typeInfo)` (`publishData` in Node). That refuses a frame above the gateway's 1 MiB cap and, like every publish method of the client, throws when the payload cannot be serialized. The frames are best-effort, so a kind that holds current state is re-published from the observer's `OnSnapshotSent`.
- `IAdapterTelemetryIngestor` runs your own parse of the typed discovered-device and device-state frames.

Both are called on your plugin's one copy for the frames of every session of its workloads, and must not throw and must
not block.

The typed frames reach `IngestDiscoveredDeviceAsync` and
`IngestDeviceStateAsync` as the SDK's records, and a value of `Telemetry` or `Metadata` is a `JsonElement`. The frames
of one adapter session reach your plugin one after the other, in the order the adapter sent
them, while each call honours its token. A call ends after 30 s (see [limits of a pooled
instance](#limits-of-a-pooled-instance)).

A native plugin has one copy, and no other replica holds one. On a cluster the backend that holds an adapter session may
not be the one that hosts the pool, and for the plugin observation replication is off: the host replicates no frames and
never calls `ObserveAsync`, `OnObservationGapAsync` or the checkpoint members. `IWorkloadObservationView` reads `Local`
while any backend holds the session, and `GetSessionOwnershipAsync` answers `Local` and never `Remote`. The ingestors of
that plugin receive the telemetry, discovery and data frames of every session of its workloads, whichever backend holds
the session: a backend that does not host the pool forwards each frame to the host as one call, the frames of one
session arrive in the order the session sent them, and a frame that cannot be forwarded is dropped and never retried.
The frames of two sessions of one workload (the adapter reconnected to another backend) are not ordered against each
other, and the new session's snapshot re-asserts. When the pool's process is replaced, each backend that holds a session
of the instance asks it to reconnect once its table shows the new incarnation, so the snapshot reaches the new copy one
or two status intervals after the start. The rest of this section is the contract of observation replication, which
concerns a plugin that has a copy beside the owner's. A native plugin has none on a cluster, and the replay tool below
checks the contract.

A copy beside the owner's hears nothing of those frames. If your plugin builds state from them (a registry of devices,
an attribute cache, the key a peer announced), that copy does not have it. Observation replication hands it the frames
you ask for. It runs when `Workloads:ObservationReplication:Enabled` is true. When unset, it follows
`Coordination:Clustered`. It is never on for a plugin with one copy on a cluster.

### Opting in: `IAdapterObservationConsumer`

`ObservedDataKinds` lists your private `DATA` kinds to replicate, and `ObservedTelemetry` the well-known frames
(`State`, `Discovered`, `Snapshot`), each a separate opt-in. Both are read once per session and must be constant for a
plugin version. They are read once, when the instance is created, and not again until it is created again. A
replica whose plugin version opts into something else reports the instance as not replicated. The version is
the one of your plugin's assembly, as the pool reports it. A kind you do not list never leaves the
owner's process, so never list a correlated reply or a frame carrying a secret, such as a key-value store, credentials
or signalling.

`ObserveAsync` is state application only. It receives the frames on every replica except the owner, in stream order,
never concurrently with this instance's ingestor, observer or restore. That holds only while your calls honour
their tokens (see [limits of a pooled instance](#limits-of-a-pooled-instance)).

- It must not call a facade that causes an effect (device events, commands, replies to the adapter), because the owner's ingestor already did, once.
- It must not read the local clock. Time-derived state uses `ReceivedAtUtc`, the owner's receive time, which is the same on every replica (and is not the device's time).
- It must be idempotent. After a checkpoint restore, frames the checkpoint already contains may be delivered again.

Extract the state application from your ingestor and call it from both. The ingestor applies state and then acts, and the observer applies state and stops. Two copies drift, and the replicas then disagree with the owner silently.

An observer that throws has that one frame skipped and logged, and it is reported as a gap, `ObserverFailed`: your state
now lacks a frame, so this replica's view of the instance reads incomplete until a checkpoint holding the frame is
restored. A slow one fills its queue, which is reported as `ReaderOverflow`. An observation or a gap notice
that takes more than 30 s, or that does not fit one 1 MiB call once JSON has escaped it, counts as a failed observer in
the same way. At that 30 s the backend stops waiting and goes on with the next observation, gap notice or restore, so an
observer that ignores its token is still running when the next call reaches it.

### What a gap means

`OnObservationGapAsync` says that frames may be missing for that instance on this replica. It never says which. The reason tells an operator why. For your code every reason means the same: until a checkpoint covering the gap is restored, do not treat your state for that instance as complete. A gap can arrive on the owner too, as `OwnerIncomplete`: the session started cold, or took over from one that ended unclean, and frames it never received are lost. A plugin whose adapter re-announces its state only on request should re-read it then.

### Checkpoints: `IAdapterObservationCheckpointSource`

`CreateCheckpointAsync` runs on the owner after a handover, every `CheckpointIntervalSeconds` when something new was
ingested, and when a replica asks. Return your state for the instance as JSON, and `Complete = true` only if you vouch
that it is whole. The owner's own incompleteness overrides your claim. The host records its position before calling you,
so the checkpoint must contain everything ingested up to then, and it may contain more. Serialise it against your own
state application. Never put a secret in it, because checkpoints are stored in Redis. One larger than half the
instance's share is rejected. A create ends after the handover drain timeout plus 10 s, at least 30 s,
and a create that ignores its token keeps running after it. After `OwnerIncomplete`,
the owner stays incomplete until you return `Complete = true` from a checkpoint created after that notification.

`RestoreCheckpointAsync` replaces this replica's state for the instance. It is never called while this process holds a
live session for the instance, nor concurrently with its ingestor or observer, and replay continues from the
checkpoint's position. It has the handover drain timeout to return. Past it the token is cancelled, the restore counts
as failed and is retried with back-off once your call returns, so honour the token. The backend's call has that timeout
plus 10 s, and at least 30 s, so the timeout above is always the one that applies to you, and at that timeout the
backend stops waiting: the instance's observations then go on at once, and the retry may call restore again while your
first call is still running. The token is cancelled in the pool, but a restore that ignores it keeps running there,
concurrently with those observations and with the retry.

Without a checkpoint source, a gap on a replica never closes: its view stays incomplete, and your command paths stay on their fallback.

### Proving your observer: `reeve-plugindev observe replay`

The two rules above (apply state and stop, and share the code with the ingestor) are discipline, and nothing in the host enforces them. The kit does, by simulating an owner and a follower in memory:

```
reeve-plugindev observe replay --plugin <your.dll> --frames <frames.jsonl> \
                               [--instance <guid>] [--timeout-seconds 30]
```

It loads your plugin twice, as an owner and a follower, each with a host facade of its own, like two replicas holding two copies. Each frame reaches the owner the way the host delivers it, decided by the same routing function the gateway calls: a private kind goes through `IngestAdapterDataFrameAsync`, `state` and `discovered` frames go through `IAdapterTelemetryIngestor` (`IngestDeviceStateAsync`, `IngestDiscoveredDeviceAsync`), a snapshot goes through the same two members entry by entry, and `health` goes to no plugin ingestor. A discovered device with a capability ending in `-candidate` goes to the host's discovery pipeline and never to your telemetry ingestor, so the replay does not give it to yours either. A plugin that opts into `ObservedTelemetry.State` therefore passes only when its telemetry ingestor and its observer build the same state, and a data-frame ingestor that ignores `state`, as its contract says, is not held against it. The frames of the kinds your plugin replicates are then handed, in order, to the follower's `ObserveAsync`, after one cold-start gap, as the host's reader opens it. The same rule the host uses decides which kinds those are: the data kinds in `ObservedDataKinds`, plus `state`, `discovered` and snapshot frames when `ObservedTelemetry` asks for them. The run fails when any of these happens:

- The follower called a facade member that causes an effect (a device event, a command, a reply to the adapter, an issue, an audit row, a checkpoint hint). The verdict names the member. The refusal is recorded on the facade side as the call is made, so catching the exception in your observer does not hide it. The owner's facade allows the same calls, because the ingestor is meant to act.
- The follower's state differs from the owner's. Both sides' `CreateCheckpointAsync` JSON is compared after the same frames, as data (property order and whitespace do not count), and the first differing path is printed with what each side had there.
- The follower's observer threw on a frame, or did not finish applying one within `--timeout-seconds`. Every replicated frame has to have been applied before the run can pass.
- The owner's checkpoint is empty, or the same before and after the replay, or the follower's is empty. A `CreateCheckpointAsync` returning a constant compares equal to itself on every run, so nothing it passes means anything. The two sides are not compared at all once one of these holds.

Exit 0 passes, 3 is one of the failures above, and 2 is a usage error. These are usage errors rather than verdicts, because a run that hits them certifies nothing:

- A plugin with no `IAdapterObservationCheckpointSource`. Without one there is no state to compare, and nothing for a replica to close a gap with.
- A frames file holding no kind the plugin replicates. A mistyped `kind` is the usual cause. The refusal prints the kinds the plugin opted into beside the kinds in the file.
- Neither copy publishing a checkpoint at all. A source that answers `null` on both sides is the same hole as having no source. An owner that publishes something the follower cannot match is the verdict above, not this.
- An option of the transport (`--redis`, `--allow-shared-redis`, `--batch-interval-ms`, `--poll-ms`). The replay has none.
- A `--timeout-seconds` below 1 or above 86400.

The replay checks what your plugin must satisfy. It does not run the transport between replicas: the host's writer, its Redis streams, the share each replica gets, gaps after the first, trimming and checkpoint restore belong to the host and are tested there, so a pass here says nothing about them.

The frames file is JSON lines, one frame per line. A kind your plugin does not replicate reaches the owner by the route above and goes no further, exactly as the gateway would treat it:

```
{"kind":"sensorReading","messageId":"m1","receivedAtMs":1726531200001,"payload":{"sensor":"kitchen","value":21}}
```

An ingestor that throws on a frame is logged as a warning and the replay carries on, as the gateway keeps a session whose sink threw. The frame is still handed to the follower, so if your ingestor threw before applying it, the follower's state differs from the owner's and the run fails on that.

The replay holds a replica to the owner, so it catches a replica that drifts. It cannot tell whether the owner itself is whole: if your ingestor builds the wrong state, a follower that builds the same wrong state passes. Completeness still rests on what your checkpoint vouches for.

### Reading freshness: `IWorkloadObservationView`

Fetch it with `TryGet<IWorkloadObservationView>()`. It comes with `workloads.command`, answers only for your own workload instances, and never throws. Anything it cannot answer is `Unavailable`.

| Availability | Meaning |
|---|---|
| `Local` | This replica holds the session, so your own state is the owner's. `Complete` is the owner's completeness. A plugin that has one copy on a cluster reads `Local` while any backend holds the session. |
| `Replicated` | State arrives through replication. `Complete`, `BehindOwner` and `OwnerPaused` say how far to trust it. It stays `Replicated` while the adapter is offline. |
| `Unavailable` | Nothing is replicated to this replica: one replica, replication off, a failed Redis read, an owner not replicating, or a plugin version mismatch. Behave exactly as a non-owner did without replication. |

On a command path that translates against state, call `CatchUpAsync` with a short timeout. It waits until this replica
has applied everything the owner had assigned when the call started, and answers from one published status of the
replica that says how far it has applied. Use your state only when the result is `Local`, or `Replicated` with
`Complete` and not `OwnerPaused`. `Complete` is `false` when the status has not applied up to the owner's position,
as when the wait ended at its timeout or a poll failed, when the owner's log could not be read at all, and when a frame
the plugin threw on or skipped is not restored yet. A restore that takes the replica back to a checkpoint does not end
the wait: the frames after the checkpoint are read and applied again first. A timeout of zero or less does not wait and
polls nothing: it answers from the status this replica last published, by the same rule. Otherwise read what you
translate against, as you would without replication. `GetFreshnessAsync` answers without waiting, from the status last
published, and a status published after the plugin threw on a frame is not `Complete`
until a checkpoint that holds the frame is restored.
`RequestCheckpointAsync` hints the owner to publish a checkpoint. It is lossy and rate-limited, so calling it in a loop
costs one write.

## Writing a canonical driver

If your plugin reports device state, it must translate onto the canonical model in both directions.

The canonical vocabulary (device types, capabilities, value kinds, enum tokens, units) is a closed, core-owned set. A plugin maps onto it and cannot invent a capability. Adding a new one is a core change. A vendor field with no canonical capability becomes a structured unmapped property, usable from workflows and never from typed features. Unmapped properties are read-only in practice, because a raw write is validated against capability rows that only the canonical descriptor creates.

A driver has three responsibilities, each a thin, testable translation:

1. **State.** Parse the vendor payload into a canonical device record with canonical keys, units and enum tokens, and push it through the typed event sink along with the raw vendor payload.
2. **Commands.** Declare typed command support and encode canonical intent onto the vendor wire.
3. **Availability.** Declare a per-instance capability availability descriptor: presence, controllability, allowed tokens, unit, minimum, maximum and step.

`CanonicalAvailability.For(deviceType)` builds the per-instance capability descriptor. Declare a channel capability with `Channels(key, controllable, channelDeclarations)` and provide at least one `ChannelDeclaration`. An empty list is invalid, and the host rejects descriptors built without channel records.

Capability declaration is truth-only. The UI renders strictly from the descriptor. A capability absent from it is neither shown nor controllable even if the typed member has a value, and presence never comes from whether a value is null. Minimum, maximum and step are per instance and enforced server-side on commands. A triple outside the catalog range is silently dropped by the builder. Option metadata (`CapabilityOption`, passed to `OpenEnum` or `TokenSet`) only annotates tokens already in the option list. Metadata the builder cannot accept is dropped and named in `DroppedOptionMetadata`, and the capability itself is always kept. A non-controllable capability is exposed read-only, and its command handler returns an explicit unsupported status. It never silently does nothing.

The authoring helper package holds the reusable coercions (vendor-to-canonical value maps, enum token maps, unit converters, typed device builders, payload readers), so a driver stays thin.

`CanonicalDeviceBuilder` starts a typed record builder: `Light`, `Outlet`, `Climate`, `MediaPlayer` and `Sensor`. Each takes the device id, source id and friendly name. The base adds `Online`/`Offline`, `LastUpdated` and `AddUnmapped`, and `Build()` returns the real record. A builder takes canonical values only, so run a vendor reading through the converters first:

```csharp
var ups = CanonicalDeviceBuilder.Sensor(deviceId, sourceId, "Rack UPS")
    .WithPower(
        watts: PowerMetricConverters.PowerToWatts(realPower, realPowerUnit),
        volts: PowerMetricConverters.VoltageToVolts(inputVoltage, "V"),
        amperes: PowerMetricConverters.CurrentToAmperes(outputCurrent, "A"))
    .WithBattery(levelPercent: batteryCharge, low: status.Contains("LB"))
    .AddUnmapped(new CanonicalUnmappedProperty("ups.status", UnmappedPropertyValueType.String, status))
    .Build();
```

`SensorDeviceBuilder` has one method per `SensorDevice` reading, named after the member, with the parameter named after its canonical unit (`WithTemperature(celsius)`, `WithCo2(partsPerMillion)`, `WithRadon(becquerelsPerCubicMeter)`). The energy readings are grouped as `WithPower(watts, wattHours, volts, amperes)`, as on the outlet builder, and the battery as `WithBattery(levelPercent, low)`. A null argument omits that reading.

See [devices](../reference/devices.md) for the canonical model, and [integrations](../reference/integrations.md#cross-protocol-driver-traps) for the driver traps that cost the most to rediscover.

### When an operator removes your device sources

A plugin that must act when an operator removes a device in Reeve (release it on the vendor side, close a pairing, delete a credential) implements `IDeviceSourceRemovalHandler` (`Reeve.PluginAbstractions.Devices`):

```csharp
public sealed class MyPlugin : IInputPlugin, IDeviceSourceRemovalHandler
{
    public string? DescribeSourceRemoval(string sourceId) =>
        "The device also leaves the bridge and must be paired again to return.";

    public async Task OnSourcesRemovedAsync(DeviceSourcesRemovedNotice notice, CancellationToken ct)
    {
        foreach (var node in notice.RemovedSourceIds.Select(NodeOf).Distinct())
            if (!notice.RemainingSourceIds.Select(NodeOf).Contains(node))
                await ReleaseAsync(node, ct);   // no source of this node is left in Reeve
    }
}
```

The host calls it after an operator's removal of a source or of a whole logical device has committed. The replica that
served the request makes the call, and forwards it to the host of your pool when it does not host it, so the handler
runs once, in your pool. Reach a connection that another process holds the way your other commands do.
One call per instance carries all of its sources in that removal. `RemainingSourceIds` is every source the instance
still has, read after the commit.

The host does not call it when the source went away because your plugin reported it (`IDeviceEventSink.DeviceRemovedAsync`), a merge or a detach moved it, or the removal was refused or rolled back. A source removed together with its plugin instance is not announced either. WASM plugins do not get the hook.

The call is best-effort and happens once. The host does not wait for the call, bounds it to 30 seconds, logs a failure and never retries. A replica that stops between the commit and the call loses the notice. Make the handler idempotent and treat a failure as "the device stays on the vendor side": log it, and let the source reappearing, if your plugin reports it again, be the operator's cue to retry. There is no persisted queue.

`DescribeSourceRemoval` returns what removing that source also does beyond deleting it in Reeve, or null. The removal dialogs of the physical device and of the logical device fetch it when they open (not with the device detail) and show it under your plugin's name as plain text, cut at 500 characters. The logical device's dialog shows a notice once per plugin, however many instances or sources repeat it. The host asks once per source, concurrently, and gives each call 2 seconds. An answer that is late, an exception (a cancellation included) or null shows nothing for that source, and the removal itself is never held up. Keep the method cheap and read local state only.

## Multi-step configuration

The multi-step flow is opt-in: implement the config-flow factory and return a non-null first step. Returning null falls back to the flat form, and the plugin metadata endpoint reports whether the flow is supported, so the frontend dispatches without per-plugin branching.

Step kinds are form, informational message, polling, validate, OAuth, and client value (see [client-gated flows](#client-gated-flows-and-client-value-steps)). A submit returns one of: next step, finish with the final configuration, retry with a correctable message, error, or poll again.

```csharp
public ConfigFlowStep? StartStep => ConfigFlowStep.Form("credentials", "Bridge address",
    [new("Host", "Hostname", PluginConfigFieldType.Text, Required: true, Sensitive: false, DefaultValue: null, Description: null)]);

public async Task<ConfigFlowResult> SubmitAsync(string stepId,
    IReadOnlyDictionary<string, object?> answers,
    ConfigFlowContext context, CancellationToken ct) => stepId switch
{
    "credentials" => await ProbeAsync(answers, context, ct),   // Retry or NextStep
    "pairing"     => new ConfigFlowResult.Poll("pairing", 2000),
    _             => new ConfigFlowResult.Error($"Unknown step '{stepId}'."),
};
```

Rules that bite:

- The issue registry is a no-op during a flow. Surface a correctable error as a retry result and a fatal one as an error result.
- The host facade during a flow is built from the requested set, so a setup wizard can test a connection with capabilities the operator is about to grant, and never beyond what the manifest declared. Steady-state and repair flows use the granted set.
- Union the sensitive-field set from the per-step declarations, not from the static schema.
- Prior-step answers are decrypted only for the duration of a submit call and are never saved in plaintext. Flow state carries a sliding expiry, so a slow interactive step does not expire an active flow. Back-navigation is enforced server-side against the recorded per-step history, not a single current-step flag.
- A step re-emitted under the same id refreshes in place, and neither the recorded history nor the wizard's progress bar gains an entry. That is how a polling step shows live progress: return the step again with a new description, and return `Poll` when there is nothing new to say. Every step kind renders its own description, so that is where per-submit news belongs.
- Flow state is ephemeral.
- An options flow reconfigures an existing instance. On every submit, including after the operator goes back a step, `context.PriorStepAnswers[OptionsFlow.PriorAnswersKey]` holds the instance's current configuration keyed by field name. A sensitive field's value there is `OptionsFlow.RedactedValue`, and a field that your `Finish` returns with that value keeps its stored value.

Every submit of a flow runs on the process that started it, whichever replica the request reaches, so a flow's work may live in memory between submits (a commissioning run, an open connection), keyed by the flow id. If that process stops, the next submit runs on another one that holds none of it, exactly as after a restart on one replica. Treat a submit for a flow you hold nothing for as a fresh start from the answers in the context.

The steps of a flow run in the pool, each submit in a scope of its own. A step may be submitted again
after the pool restarted, possibly after a first attempt that ran halfway: the operator sees "Submit this step again",
so keep a step safe to run twice. What a factory kept in memory for a flow is lost at a restart of the pool and when the
type is updated. A step that outlives its timeout loses its host services within 20 seconds, and a call it then makes
through them throws `ObjectDisposedException`; a facade a step kept from an earlier submit stops working the same way,
and no later step ever reaches it. A flow step cannot subscribe to a device state feed, take a connection lease or
register an OAuth refresh context: those belong to an instance. A repair flow of an instance that is running in the
pool, not stopped, is read from the factory that created that instance when that factory publishes at least one repair
flow, so it sees what its `Create` set and every step of the flow reaches the same factory; otherwise, and for an
instance that is not running there, it is read from the type's own factory, which shares no memory with any instance and
runs the installed version of the plugin. A repair step ends after 3 minutes and 10 seconds. A final configuration value
must be writable as JSON, and a `decimal` arrives as a number. The flow steps of
one type share sixteen places of the backend's calls to the pool, the flow steps of all types together at most
thirty-two of the pool's forty-eight, and the host calls their steps make share the type's sixteen places with every
other scope of the type.

### Choosing from a list: the `Select` field

`PluginConfigFieldType.Select` renders a labelled select in config forms, config flows and action flows. List the choices in `Options`, with unique values. The answer arrives as the chosen option's `Value`, and your plugin validates it, since a stale form can submit a value you no longer list. A field that is not required also offers "None" (an empty string).

```csharp
new PluginConfigField("nodeId", "Device", PluginConfigFieldType.Select, Required: true, Sensitive: false, null, null)
{
    Options = nodes.Select(n => new PluginConfigFieldOption(n.Id.ToString(), $"{n.Name} ({n.Id})")).ToArray(),
}
```

Options are sent for `Select` fields only. The automation editor does not render trigger configuration from the field list, so a trigger field declared `Select` gets no select there. The companion app renders no config forms, so it needs nothing. WASM descriptors cannot declare options yet.

### Client-gated flows and client-value steps

An action flow can name a client capability through `RequiredClientCapability`. Clients list the flow only when they support it, and the web application supports none. Such a flow can open on a `ClientValue` step, whose single answer field `value` the host encrypts at rest, decrypts only for `SubmitAsync`, and never logs. The host knows no capability and no kind. The plugin and the client own the strings. Repair flows refuse a `ClientValue` step. How to declare both, and the kind vocabulary, are in [client-gated flows](client-value-flows.md).

### Action results

An action flow's `Finish` dictionary reaches the client as the action's result and is never stored. The web dialog renders `Description` as text, draws `QrCode` as a QR code and lists every other key (except `Success`) as a line. The phone lists every key as a `key: value` line. The web dialog's "shown once, not stored" warning follows the `QrCode` result.

### When a flow ends without the plugin ending it

An action flow (`IInstanceActionFlow`) and a config flow (`IConfigFlowFactory`) can override `OnFlowEndedAsync(flowId, reason, ct)`. The host calls it, at most once and best-effort, when it ends the flow for the plugin: the operator aborts, a step times out or throws, or the flow reaches its deadline. A flow whose end the plugin decided (Finish or Error) claims that end first, so a later abort or timeout never calls the hook. An abort that lands while a step still runs does call it, and what the step returns afterwards is discarded.

The call runs in the background without the end waiting for it, is time-bounded, and a throw is only logged. It can arrive after the operator started a new flow, so a hook that stops a shared resource checks that it still belongs to the flow. It goes to the replica that ran the steps when that replica answers, and otherwise runs on the replica that decided the end, so reach the work through something shared and ignore a flow id you hold nothing for. The default does nothing. The table of endings, the guarantees and the cases where the plugin is not told (host stopping, a long sweeper outage, a flushed Redis) are in [the flow end hook](flow-end-hook.md).

### OAuth

Reeve can play either side of an OAuth exchange, and the two are separate stores so a compromise of one cannot decrypt the other:

| Surface | Reeve's role |
|---|---|
| Client | Authenticates at a third-party provider and holds their access and refresh tokens. This is what a config flow uses. |
| Issuer | Issues tokens to a third party for account linking. |

Declare an OAuth step with the authorization and token endpoints, the client credentials and the scopes. The host then owns everything between the popup opening and your next submit: state generation, PKCE derivation, the callback page, token exchange and persistence. You inherit these guarantees:

- `state` is 32 random bytes, expires within minutes and is single-use through an atomic read-and-delete.
- PKCE is on by default, and only the operator can permit a named plugin type to disable it.
- Both endpoints must be HTTPS, validated at load and again when the URL is built.
- The token endpoint's host must be among the hosts your manifest requests, because the exchange is your plugin's egress and passes the same host allowlist and address rule as your own HTTP calls. A `config:` host token does not admit it, because a configuration flow runs before the owner's values join the grant. Only `"*"` does.
- The redirect URI is fixed by the host, so there is no open-redirect surface. Operators behind a reverse proxy must configure the externally visible base URL.
- The callback page uses a strict content-security policy and posts to the exact origin, never a wildcard.
- Client secrets never reach a browser-bound payload.
- Stored tokens are encrypted at rest with the same primitive that protects sensitive config fields.

The tokens reach your submit of the OAuth step in `ConfigFlowContext.OAuth` and stay with the flow, so the flow may continue with more steps after the authorisation. Whichever step returns `Finish` saves them with the instance.

A token response without a positive `expires_in` counts as valid for 3600 seconds.

A background service refreshes tokens ahead of expiry and honours refresh-token rotation. When the provider rejects the refresh grant, or after repeated transient failures, it marks the instance as requiring re-authentication, audits `plugin.oauth.reauth_required` and raises the `oauth.reauth_required` issue on the instance. That is an Error alert that tells the operator to sign in again through Edit configuration. A successful refresh, or an options flow that saves new tokens, clears the flag and the alert.

## Discovery matchers

A factory may declare matchers that prefill the install form from a discovery candidate. Matching is AND across criteria, case-insensitive, and the first match wins in registration order. An unknown matcher type rejects the whole plugin at load. Discovery never installs anything by itself: an operator always reviews.

| Type | Criteria keys |
|---|---|
| `mdns` | Service type and TXT-record fields |
| `ssdp` | `serviceType` (exact), `serverPattern` (regex over the server string) |
| `usb` | `vendor`, `product` (four-digit hex, exact), `serialPattern` (regex) |
| `ble` | `manufacturerDataPrefix` (hex prefix against any company id's data), `serviceUuid`, `namePattern` |
| `dhcp` | `vendorClassIdentifier`, `hostnamePattern`, `parameterRequestListContains` |

```csharp
public IReadOnlyList<PluginDiscoveryMatcher> DiscoveryMatchers =>
[
    new(Type: "usb",
        Criteria: new Dictionary<string, string> { ["vendor"] = "1cf1", ["product"] = "0030" },
        Prefill:  new Dictionary<string, string> { ["SerialPort"] = "{{devicePath}}" }),
];
```

Declare more specific matchers before less specific ones. A candidate's source label is data, not a matcher type. Core holds no per-vendor discovery code, so claim candidates from any source by matching on the emitted metadata. Discovery metadata is allowlisted for privacy: raw hardware addresses are hashed or masked rather than stored. See [discovery](../reference/discovery.md).

## Device onboarding

In phone-driven onboarding the user scans a code in the mobile app and the device joins. To support it, implement `IDeviceOnboardingProvider` on the live plugin instance, never on the factory. That runtime type check is what makes an instance offerable. Listing `onboarding` in the manifest's capabilities affects marketplace filtering, not offerability. `OnboardingKind` is a wire string (`"matter"`), never a numeric ordinal. The host routes strictly on `{kind, pluginInstanceId}` and has no default provider.

```csharp
public sealed class MyPlugin : IReevePlugin, IDeviceOnboardingProvider
{
    private ThreadOperationalDataset? _cached;

    public string OnboardingKind => "matter";
    public string DisplayName    => "Matter";

    // Reads what the border router serves now, and keeps it in memory. No mutation, no timer, no window opened.
    public async Task<OnboardingContext> GetContextAsync(CancellationToken ct)
    {
        _cached ??= await ReadBorderRouterDatasetAsync(ct);
        return new OnboardingContext { Thread = _cached };
    }

    public Task<CommissionResult> CompleteOnboardingAsync(
        OnboardingResult result, OnboardingContext context, CancellationToken ct)
        => CommissionByAddressAsync(result.NetworkLocation, result.Passcode, ct);
}
```

`CompleteOnboardingAsync` returns the commissioned node and does not create a Reeve device row. Device sync owns that, correlating the node it reports back to a device.

### `GetContextAsync` must be idempotent

The host asks for a context three times in one onboarding flow: when it builds the offer list, when it validates the target at initiate, and when it commissions. It keeps no copy in between, because an `OnboardingContext` carrying a Thread dataset embeds the Thread network key, and a stored snapshot would put that credential in the database in plain `jsonb`. See [secrets and audit](../architecture/security/secrets-and-audit.md).

`GetContextAsync` must therefore read the current state and nothing else. It must not mint or rotate a dataset, form or re-form a network, open a commissioning window, allocate an ephemeral credential, or start a timer. A provider that does any of those does it three times per flow, including at the commission, and the failure is silent: nothing in the manifest refuses such a plugin.

- **Be fast, and cache in memory.** Offer enumeration calls every offerable instance and allows each only `Onboarding:Service:ProviderContextTimeout` (5 s by default) before reporting it unavailable. Holding the answer in a field is the expected shape. The first-party Matter plugin reads its Thread Border Router once and serves the cached dataset thereafter. Keep that cache in memory only, because this value must not be written down. Invalidate it when the underlying network identity actually changes, which for Matter means a fabric reset.
- **Decide what a transient fault does.** Throwing is allowed, and the host degrades. The offer is shown disabled with a generic reason, initiate returns target-unavailable and creates no session, and the commission fails the session retryably while it is still pending, so it is never stranded mid-commission. Returning an empty `OnboardingContext` instead keeps the flow alive. That is right when the rest of onboarding works without the context (a Matter device already on the network commissions by address and never reads the Thread dataset). Do not pick one by accident: an empty context reaches `CompleteOnboardingAsync`, and if your commission needs the context to succeed, that is the path that fails confusingly.

## User interface, diagnostics and telemetry

A plugin ships no frontend code. Expose server-driven views as a component kind plus a payload, and the frontend renders them generically. A new capability hangs off the live plugin instance, never off a new factory member.

Diagnostics are opt-in per instance and always rendered in the most restrictive sandbox. The host redacts the assembly path and internal hostnames before the payload leaves the server. Host configuration redaction is schema-driven and recursive, while plugin-supplied data is redacted by a key-suffix heuristic only. Absent plugin data means the key is omitted, not present and null. Diagnostics never return a server error because a plugin threw: the failure is enveloped and logged. Drain and diagnostics collection both use a bounded wait rather than cancellation alone, because an uncooperative plugin ignores the token. The runaway task is abandoned and its result discarded.

Limits on what you return:

- The heuristic redacts, recursively into nested objects and arrays, any key ending in key, token, secret or password, case-insensitively. Name your fields to match it.
- A serialised payload past one mebibyte is discarded whole, with a too-large marker, never truncated.
- Collection runs on a thread-pool thread inside the HTTP request, not on your receive loop, so it must never block synchronously.

Name your meter `Reeve.Plugins.<typeId>`, within the plugin meter namespace `Reeve.Plugins.*`, and your instruments are exported to the same pipeline as core metrics with no host change. The host subscribes to the whole namespace by wildcard, so never add your meter name to host startup. Tag measurements with low-cardinality labels (outcome, result, operation), never with device ids or payloads.

### How the pool collects your meter

A plugin creates its meter and instruments from the framework's `System.Diagnostics.DiagnosticSource`; no host service
is involved. The pool listens to every meter in the namespace, and the backend exports what it hears under the same
meter, instrument and tag names. What the pool does:

- **Delay.** The pool folds measurements for five seconds and then reports them, so a value reaches the backend's
  exporter up to five seconds after the plugin records it. A counter or up-down counter is summed per tag set over that
  time, a gauge keeps its last value per tag set, and a histogram sends every value it recorded.
- **Observable instruments.** The pool calls every callback of every plugin meter once every five seconds, one after the
  other on the pool's metrics loop. A callback that does not return holds back every plugin meter of that pool, so it
  must return quickly and must not throw; a callback that throws is logged when the number of failing callbacks changes,
  not on every round, and its measurements of that round are missing. A callback that never returns also holds back
  the pool's exit until the backend stops the pool.
- **Disposal.** Dispose the meter when your instance is disposed. An undisposed meter keeps its instruments and series
  until the pool restarts; the backend drops them when the meter is disposed, and all of them when the pool's session
  ends. The 256 meters and 1024 instruments are counted for the whole pool: a plugin that creates a meter per instance
  and never disposes it adds one at every create of an instance (a configuration change, an update, a recovery), and
  once the table is full no plugin of the pool gets a new instrument until a plugin disposes a meter or the pool
  restarts. A restart of the pool starts every counter from zero, as a restart of the backend does.
- **Tag values.** A tag value is sent as a string, a boolean, a whole number or a number, and `null` stays `null`. A
  value of any other type is told apart from the others by its own `Equals` and is sent as its text in the invariant
  culture, so give such a type value equality. The pool calls that type's `GetHashCode`, `Equals` and `ToString` while
  it holds the one lock every plugin's measurement takes, so they must return at once: a member that blocks stalls the
  measurements of every plugin in the pool. Strings, numbers, booleans, enums, `Guid`, `Uri` and records behave as you
  expect. A `float` or `double` that is not finite is sent as the text `NaN`, `Infinity` or `-Infinity`.
- **Limits.** A pool collects at most 256 meters and 1024 instruments of the namespace. A meter or instrument name is at
  most 255 characters, a unit 63, a description 1024; a tag set holds at most 32 tags, a key at most 128 characters and
  a text value at most 256; a histogram advises at most 64 bucket boundaries with finite values. Per instrument and
  five-second round, at most 2000 distinct tag sets are kept and at most 8192 histogram values. A text that is not
  well-formed Unicode is refused. An instrument of a whole-number type (`byte`, `short`, `int`, `long`) is exact only
  up to 2^53 (9007199254740992): a value beyond ±2^53, and a counter or up-down counter sum that would go beyond it, is
  dropped and counted, and a whole-number histogram that advises a bucket boundary beyond ±2^53 is not collected. A
  negative delta on a `Counter` is dropped and counted as well, although `Counter<T>.Add` accepts it: a counter only
  goes up, so use an `UpDownCounter` for a value that falls. A value that is not finite is dropped and counted when it
  is recorded, and so is a double counter sum that overflows to infinity, when the round is reported. A pool numbers
  its meters and instruments with 32-bit identifiers for as long as it lives and never reuses one. After 2^31 - 1
  instruments no new instrument is collected, and after 2^31 - 1 meters no new meter is, although a new instrument of
  a meter the pool already holds still is; the pool logs a warning that names each one it leaves out. A plugin that
  creates and disposes meters continuously should keep its meters instead. A histogram whose bucket boundaries are not
  strictly ascending, as numbers of double precision, is not collected either. What is over a limit is left out, never
  cut: an instrument over a limit is not collected, and the pool logs a warning that names it and the reason; a
  measurement over a limit is counted, and the backend logs a warning with the count of the measurements the pool
  dropped (`The pool dropped <n> plugin measurements before they reached the backend.`). The pool's own warnings reach
  the backend's log as lines of the pool's output at Information, each prefixed `Pool default:`, so an installation
  that keeps Warning and above sees only the backend's warning; see [the troubleshooting entry for a pool's
  output](../operations/troubleshooting.md#plugins).
- **Your own copy of the framework assembly.** The pool hears the instruments of the framework's
  `System.Diagnostics.DiagnosticSource`. A plugin that ships its own copy of that assembly creates instruments the pool
  does not hear, so they are not collected; do not ship it.

The measurements of the last seconds before the pool stops are lost: the pool sends no final report, because it tears
down after the session has ended.

## Testing

- Drive the real mapper end to end for every vendor wire-translation test.
- Substitute the host facade, and assert that a missing capability degrades rather than throws.
- Assert on secret shape, never on a real credential.
- Cover the round trip: every controller-writable attribute needs an observer, every observed attribute must be reconciled by the state projection, and where one direction derives a value the other must use the identical rule.

The developer tool can watch (rebuild and call the reload endpoint), test against the authoring test kit, validate (run the pre-flight checks locally), and validate and render a deployment. It drives the host's existing endpoints and never a parallel hot-reload path.
