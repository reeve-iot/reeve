# WIT contract for WebAssembly plugins

This directory holds `reeve-plugin.wit`, the [WIT](https://component-model.bytecodealliance.org/) definition of the
interface between the Reeve backend and a WebAssembly plugin: which host functions a module may import and which
functions it must export. It is the contract the per-language
[guest SDKs](https://github.com/reeve-iot/reeve/blob/main/sdk/README.md) implement. Where the runtime's JSON shapes
and this file disagree, the WIT file is right.

The WebAssembly lane is experimental. No production plugin is built on it, and a Reeve release may extend this
contract, replace it with a new major version or remove the lane.

## Getting the file

The WIT package is published as an OCI artifact, `ghcr.io/reeve-iot/reeve-wit:<WIT package version>`, for example
`ghcr.io/reeve-iot/reeve-wit:1.0.0`. Pull it with [oras](https://oras.land):

```bash
oras pull ghcr.io/reeve-iot/reeve-wit:1.0.0
```

Each SDK also carries a copy of the file, so a plugin that uses an SDK does not need to fetch it separately.

## Contents

`reeve-plugin.wit` declares package `reeve:plugin@1.0.0`:

- Shared record types such as the plugin and block descriptors.
- The baseline `host` interface, always linked: `log`, `secret-protect` and `secret-unprotect`, `audit-write`,
  `issue-raise` and `issue-clear`, and the `device-emit-*` functions for a plugin's own devices
  (`device-emit-discovered` registers a device, `device-emit-state`, `device-emit-availability` and
  `device-emit-removed` report on it).
- The `host-capabilities` interface, whose functions work only when the manifest permission behind them is granted.
- Four worlds, listed below.

### Worlds

| World | Purpose |
|---|---|
| `workflow-block` | A pure `inputs → outputs` transform used as a workflow block. Imports only the baseline `host` interface and gets no gated capabilities |
| `notification-sink` | A notification integration. May import `host-capabilities`, typically `http-fetch` |
| `http-endpoint` | A request and response handler mounted at a route under the plugin's prefix. Gated by `http.endpoints` |
| `trigger` | The host pushes device-state snapshots to `on-event` and the guest returns a boolean fire decision. The host owns the subscription |

A fired WASM trigger cannot carry a payload: its runs see an envelope holding only the host-set `id` and `firedAt`.

The lane has no MQTT. The host refuses a module that reports the kind `mqtt-subscriber` or `device-driver` with the
reason `removed_kind`, and a module that imports `mqtt-publish` fails to load. A plugin that talks to a broker is a
native plugin with its own client. A module of another kind can still report devices through
the `device-emit-*` imports, for example an `http-endpoint` that receives a vendor's webhook. Such devices take no
commands, because no WASM kind has a command path.

### The `on-event` contract

The `trigger` world is push-driven. The host calls the guest's `on-event` once per event, and the guest must return
promptly: no loops, sleeps or long blocking I/O in the handler. The host owns the long-lived connection and the event loop, and the guest is a quick reaction that
parses the event, calls host imports and returns. The host delivers one event at a time per instance and gives each a
10 second timeout. A handler that exceeds it is cancelled, the event may be dropped and the host logs it. The workflow
that a fired trigger starts runs under the host's own lifetime, not the per-event budget.

### Baseline limits

Per plugin instance, `audit-write`, `issue-raise` and `issue-clear` take at most 60 calls a minute and `log` 600. The host drops the
rest of that minute. A `log` line below the host's log level is dropped without being counted. An audit record is
stored as `plugin/<type-id>/<action>`, cut to 100 characters, with the plugin's type and instance and the action as
given in its metadata.

Every module runs with its memory capped at 32 MiB, and a call is stopped once it has run 30 seconds.

### Gated imports

Each import is linked to a real implementation only when its permission is granted. Otherwise it returns
`err("permission_denied")`, the WebAssembly counterpart of `PluginPermissionDeniedException`. The implementations
delegate to the same facades native plugins use, so the device-type scope and the denials apply identically.

| Permission | Imports |
|---|---|
| `http.outbound` | `http-fetch(request) → response`, subject to the egress guard |
| `devices.read` | `devices-list`, `devices-get`, `device-meta-get`, `device-meta-set`, `device-meta-delete` |
| `devices.control` | `devices-control(id, cmd)` |
| `scenes.control` | `scenes-list`, `scenes-activate` |
| `settings` | `settings-get`, `settings-set`, keyed by `integrationKey` and `settingKey` |
| `storage` | `storage-get`, `storage-put`, `storage-delete`, `storage-exists`, with base64 bytes |
| `plugins.invoke` | `plugins-get-peers`, `plugins-invoke` |
| `users.push` | `users-push-list`, `users-push-delete` |
| `cache` | `cache-get`, `cache-set` (with a TTL in seconds), `cache-remove`, `cache-get-delete`. A per-instance namespaced distributed cache with a 30 day TTL ceiling |
| `oauth.client` | `oauth-client-get-token(instanceId)`, a read-only view of a third-party token set |

### What a module cannot do

- Provide a server-side OAuth issuer store. The `oauth` issuer facade returns an object the plugin must supply, and a
  sandboxed module cannot provide one. The client-side `oauth.client` read import is available.
- Hold a connection of its own (a WebSocket, a raw socket, a broker session) or run work concurrently with a handler.
  Calls into a module are synchronous. A subscription to device state is the host's job, through `trigger`.

## Versioning

The package version is part of the declaration, `package reeve:plugin@MAJOR.MINOR.PATCH`, and follows
[Semantic Versioning](https://semver.org/). A plugin manifest names the version it was built against in `abiVersion`
(for example `"abiVersion": "1.0.0"`). The ABI version is independent of the Reeve release version. The host loads only modules whose ABI version has the host's ABI major version
(1). A module with any other major version is refused at load time with an error. While the lane is experimental, any
Reeve release may move the host to a new major version.

These changes need a new major version:

- Removing or renaming an exported function (`describe`, `execute`).
- Changing a function signature (parameter or return types).
- Removing, renaming or reordering a field in a `record`.
- Adding a case to a `variant` or `enum` that guests match on. A new `plugin-kind` is the exception: the host maps
  the kind by name, refuses one it does not know and no existing guest emits it, so it counts as additive.
- Removing an interface from a world's imports.

While the lane is experimental a release may also remove a kind or an import inside the major version, when a major
version would stop every module, including those that do not use what is removed, from loading. The
[changelog](https://github.com/reeve-iot/reeve/blob/main/CHANGELOG.md) names each such removal.

These are safe in a minor or patch version:

- Adding an import interface or a gated import, which a guest is free not to call.
- Adding a `plugin-kind`.
- Adding an optional export.
- Adding `record` types that existing signatures do not use.
- Changing documentation comments.

## Runtime

The runtime is [Extism](https://extism.org/). The host and guests exchange JSON in byte buffers and call host functions
through Extism, not through the Component Model wire format. The WIT file is still the reference for every record and
function name. The descriptor JSON uses camelCase field names.

See [Plugin host](https://github.com/reeve-iot/reeve/blob/main/docs/architecture/plugins.md) and [Plugin trust](https://github.com/reeve-iot/reeve/blob/main/docs/architecture/security/plugin-trust.md)
for the architecture and the trust model, and the [SDK overview](https://github.com/reeve-iot/reeve/blob/main/sdk/README.md) for the guest SDKs.
