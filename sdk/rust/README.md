# reeve-plugin-sdk (Rust)

Guest SDK for authoring **WASM plugins** for the [Reeve](https://github.com/reeve-iot/reeve)
home-automation platform, in Rust, targeting the `reeve:plugin@1.0.0` ABI.

A Reeve WASM plugin is an [Extism](https://extism.org) module. The host links
capability functions under the `extism:host/user` namespace and exchanges
camelCase JSON over the Extism byte-buffer ABI. This SDK wraps that raw contract
in idiomatic Rust:

- typed host-capability wrappers returning `Result<_, HostError>`, with
  `permission_denied` distinguishable as `HostError::PermissionDenied { code }`;
- a typed `PluginDescriptor` builder for `describe()`;
- export scaffolding (typed input/output shapes) for the **workflow-block** and
  **notification-sink** worlds, and the host-push worlds.

The canonical WIT contract-of-record ships in this package at
[`wit/reeve-plugin.wit`](wit/reeve-plugin.wit).

## Install

The crate is used straight from this repository. In your plugin's `Cargo.toml`:

```toml
[package]
name = "my-reeve-plugin"
version = "0.1.0"
edition = "2021"

[lib]
crate-type = ["cdylib"]   # Extism plugins are wasm cdylibs

[dependencies]
reeve-plugin-sdk = { git = "https://github.com/reeve-iot/reeve", tag = "v1.0.0" }
extism-pdk = "1"
serde_json = "1"
```

Cargo finds the crate under `sdk/rust/` of that repository by its name. Pin `tag` to the Reeve release whose host you
target. To work against a local checkout, use `reeve-plugin-sdk = { path = "../reeve/sdk/rust" }` instead.

## Build

Add the wasm target once, then build a release cdylib:

```sh
rustup target add wasm32-unknown-unknown
cargo build --release --target wasm32-unknown-unknown
```

The artefact is `target/wasm32-unknown-unknown/release/<crate_name>.wasm`
(underscored). That `.wasm` is the `moduleAssetName` you reference from your
`reeve-plugin.json` manifest.

> `wasm32-wasip1` also works if your plugin needs WASI; for pure capability-based
> plugins `wasm32-unknown-unknown` is smaller and sufficient.

To build and test the bundled example:

```sh
cargo build --release --target wasm32-unknown-unknown --manifest-path examples/notification-webhook/Cargo.toml
cargo test            # runs the SDK's host-side unit tests (envelope decode etc.)
```

## Host-capability API

All wrappers live in [`host`](src/host.rs) and return `Result<_, HostError>`
([`error`](src/error.rs)). Call them from inside an export; a `HostError`
`?`-propagates straight out of any `FnResult`.

| Function | Host fn | Permission gate | Returns |
|---|---|---|---|
| `host::log(msg)` / `host::log_level(level, msg)` | `log` | baseline | (fire-and-forget) |
| `host::secret_protect(&[u8])` | `secret_protect` | baseline | `Vec<u8>` (opaque blob) |
| `host::secret_unprotect(&[u8])` | `secret_unprotect` | baseline | `Vec<u8>` (plaintext) |
| `host::audit_write(action, entity_type, entity_id?, metadata?)` | `audit_write` | baseline | `()` |
| `host::issue_raise(&Issue, severity)` | `issue_raise` | baseline | `()` |
| `host::issue_clear(code)` | `issue_clear` | baseline | `()` |
| `host::http_fetch(&HttpRequest)` | `http_fetch` | `http.outbound` | `HttpResponse` |
| `host::devices_list()` | `devices_list` | `devices.read` | `Vec<RawJson>` |
| `host::devices_get(device_id)` | `devices_get` | `devices.read` | `Option<RawJson>` |
| `host::devices_control(device_id, &command)` | `devices_control` | `devices.control` | `RawJson` |
| `host::device_emit_state(source_id, state_json)` | `device_emit_state` | baseline | `()` |
| `host::device_emit_availability(source_id, online)` | `device_emit_availability` | baseline | `()` |
| `host::device_emit_removed(source_id)` | `device_emit_removed` | baseline | `()` |
| `host::mqtt_publish(topic, payload, qos, retain)` | `mqtt_publish` | `mqtt.outbound` | `bool` |
| `host::device_meta_get(device_id)` | `device_meta_get` | `devices.read` | `Option<RawJson>` |
| `host::device_meta_set(device_id, &metadata)` | `device_meta_set` | `devices.read` | `()` |
| `host::device_meta_delete(device_id)` | `device_meta_delete` | `devices.read` | `()` |
| `host::scenes_list()` | `scenes_list` | `scenes.control` | `Vec<RawJson>` |
| `host::scenes_activate(scene_id)` | `scenes_activate` | `scenes.control` | `()` |
| `host::settings_get(integration_key, setting_key)` | `settings_get` | `settings` | `Option<String>` |
| `host::settings_set(integration_key, setting_key, value)` | `settings_set` | `settings` | `()` |
| `host::storage_get(key)` | `storage_get` | `storage` | `Option<Vec<u8>>` |
| `host::storage_put(key, &[u8])` | `storage_put` | `storage` | `()` |
| `host::storage_delete(key)` | `storage_delete` | `storage` | `bool` |
| `host::storage_exists(key)` | `storage_exists` | `storage` | `bool` |
| `host::cache_get(key)` | `cache_get` | `cache` | `Option<String>` |
| `host::cache_set(key, value, ttl_seconds)` | `cache_set` | `cache` | `bool` |
| `host::cache_remove(key)` | `cache_remove` | `cache` | `bool` |
| `host::cache_get_delete(key)` | `cache_get_delete` | `cache` | `Option<String>` |
| `host::plugins_get_peers()` | `plugins_get_peers` | `plugins.invoke` | `Vec<RawJson>` |
| `host::plugins_invoke(plugin_type_id, payload, instance_id?)` | `plugins_invoke` | `plugins.invoke` | `String` |
| `host::users_push_list(user_id)` | `users_push_list` | `users.push` | `Vec<RawJson>` |
| `host::users_push_delete(device_id)` | `users_push_delete` | `users.push` | `()` |
| `host::oauth_client_get_token(plugin_instance_id)` | `oauth_client_get_token` | `oauth.client` | `Option<OAuthClientTokenSet>` |

Base64 on the wire (secrets, HTTP bodies) is handled internally — you pass and
receive raw bytes. Device payloads are canonical JSON owned by the host, so they
are carried verbatim as `RawJson` (a thin `serde_json::Value` wrapper).

### Distinguishing a permission denial

A capability whose manifest permission was not granted returns
`HostError::PermissionDenied { code, message }`:

```rust
use reeve_plugin_sdk::host::{self, HttpRequest};
use reeve_plugin_sdk::HostError;

match host::http_fetch(&HttpRequest::get("https://api.example/health")) {
    Ok(resp) => { /* use resp.status, resp.body, ... */ }
    Err(e) if e.is_permission_denied() => {
        // e.permission_code() == Some("http.outbound")
    }
    Err(e) => { /* HostError::HostError / InvalidRequest / NotSupported / Sdk */ }
}
```

The other machine error values map to `HostError::InvalidRequest`,
`HostError::HostError`, `HostError::NotSupported`; an unrecognised value (a newer
host) becomes `HostError::Unknown { error }`; SDK-side failures (bad envelope,
null response) become `HostError::Sdk`.

### Exports

Use `#[plugin_fn]` (re-exported via `extism_pdk`). Each export reads the plugin
INPUT buffer and writes the OUTPUT buffer.

- **workflow-block:** export `describe` + `execute`.
  `execute` reads `BlockExecuteInput { block_type_id, inputs }` and writes
  `BlockExecuteOutput { outputs }`.
- **notification-sink:** export `describe` + `send` + `test`.
  `send` reads `NotificationInput { title, message, level?, user_id? }`;
  `test` writes `[ChannelTestResult { channel_name, success, error_message? }]`.
- **http-endpoint:** export `describe` + `handle_request` (`EndpointRequest` → `EndpointResponse`).
- **trigger / mqtt-subscriber / device-driver:** export `describe` + `on_event`
  (reads `DeviceEvent`, a trigger returns `FireDecision`); a device-driver also exports
  `execute` (reads `DriverCommand`). See [`examples/mqtt-device-driver`](examples/mqtt-device-driver).

> **A trigger needs `devices.read`.** The host delivers device-state events to a trigger only
> when its granted permissions include `devices.read`, and only for the device types the grant
> covers. A trigger without that grant is armed but never receives an event, and the host logs a
> warning when it arms it.

> **`on_event` and `execute` must not block.** The host calls your handler once per event and you must return
> promptly: no loops, no sleeps, no long-running or blocking I/O. The host owns the connection or subscription and the
> event loop, so your guest is a quick reaction: parse the event, call host imports, return. The host delivers one
> event at a time per instance and gives each a 10 second timeout. A handler that exceeds it is cancelled and the
> event may be dropped. A fired trigger's downstream workflow runs under the host's lifetime, not your budget.

Build the descriptor with `PluginDescriptor::block(...)` /
`PluginDescriptor::notification_sink(...)` and the chaining helpers. See
[`examples/notification-webhook`](examples/notification-webhook) for a complete,
working notification-sink (Rust is the reference SDK).

## ABI version

This crate's version and the WIT world it targets move together. The current crate targets `reeve:plugin@1.0.0`.
`describe()` reports `schemaVersion = "1.0.0"` (`reeve_plugin_sdk::ABI_VERSION`), and the host loads only modules whose
manifest `abiVersion` has its own major version (1), refusing every other major version. The versioning rules are in
the [WIT README](https://github.com/reeve-iot/reeve/blob/main/wit/README.md#versioning). The contract is the bundled
[`wit/reeve-plugin.wit`](wit/reeve-plugin.wit), also published as `ghcr.io/reeve-iot/reeve-wit`.

## Licence

MIT, see [LICENSE](LICENSE).
