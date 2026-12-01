# Reeve WebAssembly plugin SDKs

Guest SDKs for writing sandboxed, capability-gated Reeve plugins that compile to WebAssembly. Each SDK is a thin
wrapper over its language's [Extism](https://extism.org) PDK and implements the `reeve:plugin@1.0.0` host ABI: the
host-import wrappers (a denied capability surfaces as a typed `permission_denied` error), the response-envelope
handling, and the `describe`, `execute`, `send`, `test` and `on_event` export scaffolding. The contract is
[`/wit/reeve-plugin.wit`](../wit/reeve-plugin.wit), published as the OCI artifact `ghcr.io/reeve-iot/reeve-wit`.

The WebAssembly lane and these SDKs are experimental. No production plugin is built on them, and a Reeve release may
extend the ABI, replace it with a new major version that stops loading existing modules, or remove the lane.

The SDKs cover every gated facade the host can serve: HTTP egress, devices (read, control, metadata, events), scenes,
settings, storage, the distributed `cache` (per-instance namespaced, TTL-bounded), peer invoke, user push devices
and read-only `oauth.client` tokens. The `trigger` world lets the host own a device-state subscription and push
events to the guest's `on_event`. The server-side `oauth` issuer store is the one facade a guest cannot serve, and
the lane has no MQTT: a plugin that talks to a broker is a native plugin with its own client. See the
[WIT README](../wit/README.md).

| Language | Package | Directory | Extism PDK | Use |
|---|---|---|---|---|
| Rust | `reeve-plugin-sdk` (crate) | [`rust/`](rust/) | `extism-pdk` | Git dependency on this repository, `cargo build` |
| Go | `github.com/reeve-iot/reeve/sdk/go` (module) | [`go/`](go/) | `github.com/extism/go-pdk` | `go get` at `@main` or a commit, `tinygo build` |
| Python | `reeve-plugin-sdk` | [`python/`](python/) | `extism-py` (PDK CLI) | `pip install` from this repository, `extism-py` |

Rust is the reference SDK. The Python SDK keeps its `@extism.import_fn` host stubs and `@extism.plugin_fn` exports in a
generated entry file, because extism-py scans only that file. See [`python/README.md`](python/README.md).

CI builds each SDK when `sdk/` or `wit/` changes. It builds every directory under `examples/` and runs
`tools/wasm-export-check.pl` on each module. That check reads the kind the example's descriptor declares and fails when
the module's export section lacks one of that kind's entry points, plus `handle_peer_call` when the descriptor opts
into peer calls (`ExposePeerCall()`, `expose_peer_call()`, or the `ExposesPeerCall` and `exposes_peer_call` fields).

There is also a Node.js client for sidecar workloads, [`node-workload-client/`](node-workload-client/), which is a
different thing: it is for adapter processes that connect to the backend's workload gateway, not for sandboxed plugins.

## What a plugin needs (end to end)

1. Create the plugin. Pick a language SDK above, implement `describe` and the exports of the plugin's kind (`execute`
   for a workflow block, `send` and `test` for a notification sink), and call the capability wrappers (`http_fetch`
   and others) as needed. Each example directory builds a working `.wasm`.
2. Write the manifest, `reeve-plugin.json`. It declares `loader: "wasm"`, `moduleAssetName`, `abiVersion: "1.0.0"`, the
   requested `permissions` and the `sha256` of the `.wasm`.
3. Publish the `.wasm` and the manifest as an OCI artifact (`oras push`) to any registry, or attach them to a GitHub or GitLab
   release (see [Plugin distribution](../docs/reference/plugin-distribution.md)).
4. The operator adds the repository in the Reeve admin UI. The plugin appears in the marketplace and the operator grants
   the requested permissions at install.
5. At run time a granted capability is a live host import. A capability that was not granted returns
   `permission_denied`, and the host enforces that on every call.

See each SDK's `README.md` for the exact build commands and the capability API.

## Peer RPC (`plugins.invoke`)

One plugin can call another at runtime through the host. The call is an **opaque string RPC**: you pass a
target **plugin type id** + a **string payload** and get a **string** back. The host neither defines nor
inspects the payload/reply — the serialization and meaning are a contract **between the two plugins**. Only a
string crosses the boundary, so there is no shared-type coupling and the producer can still hot-unload.

**Consume** (caller — needs the `plugins.invoke` grant):

```rust
// Rust: discover peers, then invoke one by type id (instance_id narrows when >1 of the type runs).
let peers = reeve_plugin_sdk::host::plugins_get_peers()?;            // Vec<RawJson> of {instanceId, pluginTypeId}
let reply = reeve_plugin_sdk::host::plugins_invoke("acme.player", r#"{"op":"now-playing"}"#, None)?; // -> String
```
```go
// Go:
peers, _ := reeve.PluginsGetPeers()
reply, err := reeve.PluginsInvoke("acme.player", `{"op":"now-playing"}`, "") // instanceID "" = the only one
```

Errors: `not_supported` when no peer-callable instance of the type runs; `invalid_request` when the type has
more than one instance and no instance id was given. `not_supported` (code `peer_unavailable`) and an empty
`plugins_get_peers` list also appear while the replica is fenced, and mean "not now, retry": the peer is running and
answers again after readmission, so do not disable the feature on one refusal.

**Expose** (producer — opt in; no permission needed, just export the handler):

```rust
// Rust: set exposesPeerCall in describe() AND export handle_peer_call.
let d = PluginDescriptor::notification_sink("Acme Player").expose_peer_call();
#[plugin_fn]
pub fn handle_peer_call(input: String) -> FnResult<String> {
    let call: reeve_plugin_sdk::export::PeerCallInput = reeve_plugin_sdk::export::parse_input(&input)?;   // {callerPluginTypeId, callerInstanceId, payload}
    Ok(now_playing_json(&call.payload))
}
```
```go
// Go: NewDescriptor(...).ExposePeerCall() (or set descriptor.ExposesPeerCall = true), AND export handle_peer_call.
// Full producer example: sdk/go/examples/peer-service.
//go:wasmexport handle_peer_call
func handle_peer_call() int32 {
    return reeve.HandlePeerCall(func(callerType, payload string) (string, error) { return nowPlaying(payload), nil })
}
```

On the **native** lane the producer implements `IPeerCallHandler` and the consumer resolves
`IPluginHostServices.TryGet<IPeerPluginInvoke>()?.InvokeAsync(pluginTypeId, payload, instanceId)`:

```csharp
// Producer plugin (native): expose a peer service by implementing IPeerCallHandler.
public sealed class PlayerPlugin : IOutputPlugin, IPeerCallHandler
{
    public Task<string> HandlePeerCallAsync(PeerCallContext caller, string payload, CancellationToken ct)
        => Task.FromResult(NowPlayingJson(payload));
    // ... IReevePlugin members ...
}
// Consumer (e.g. a workflow block) — needs the plugins.invoke grant:
var reply = await HostServices.TryGet<IPeerPluginInvoke>()!.InvokeAsync("acme.player", "{\"op\":\"now-playing\"}");
```
