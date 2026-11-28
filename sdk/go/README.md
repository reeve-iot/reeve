# Reeve Plugin SDK for Go

Author **Reeve home-automation WASM plugins** in Go. This SDK targets the
`reeve:plugin@1.0.0` host ABI over the Extism byte-buffer ABI and compiles to
WASI with **TinyGo**.

- Module path: `github.com/reeve-iot/reeve/sdk/go`
- SDK / ABI version: 1.0.0
- Reference contract: [`wit/reeve-plugin.wit`](./wit/reeve-plugin.wit), a copy of the file in the repository's `wit/` directory
- Underlying PDK: [`github.com/extism/go-pdk`](https://github.com/extism/go-pdk)

## Install

```sh
go get github.com/reeve-iot/reeve/sdk/go@main
```

The module lives in a subdirectory of the Reeve repository and is versioned with the repository, so there is no
separate `sdk/go/vX.Y.Z` tag. To pin a release, use the pseudo-version of the commit the release tag points at
(`go get github.com/reeve-iot/reeve/sdk/go@<commit>`).

You also need the TinyGo toolchain to compile to WASM:

- TinyGo with `//go:wasmexport` support (CI builds the examples with 0.44.0)
- Go ≥ 1.24 in your plugin's `go.mod` (the language version that introduced `//go:wasmexport`)

## Build

A plugin is a Go `main` package whose exports are `//go:wasmexport` functions. Build it
to a WASI reactor module with TinyGo:

```sh
tinygo build -o plugin.wasm -target=wasip1 -buildmode=c-shared -no-debug .
```

`-target=wasip1` produces a WASI module; `-buildmode=c-shared` makes it a reactor, whose
`_initialize` the host runs before the first export call; `-no-debug` strips DWARF to shrink the
artefact. Both the reactor build and `//go:wasmexport` are required: a command module (no
`-buildmode=c-shared`) or an `//export` directive builds, but every export call panics inside the
TinyGo runtime. The output `plugin.wasm` is the `moduleAssetName` you reference from your
`reeve-plugin.json` manifest.

> The plain `go build` toolchain cannot link Extism host imports; **TinyGo is
> required** to build the `.wasm`. Host-side unit tests (the pure envelope/error
> mapping) still run under standard Go — see [Testing](#testing).

## What you write

A plugin is a `main` package. Use the SDK's scaffolding helpers as the one-line
bodies of your `//go:wasmexport` functions. The exports live in your plugin's `package main`,
not in the SDK.

The kinds are workflow-block (`describe` and `execute`), notification-sink
(`describe`, `send` and `test`), http-endpoint (`describe` and `handle_request`), and the
host-push worlds trigger, mqtt-subscriber and device-driver (`describe` and `on_event`,
plus `execute` for a device-driver; use `HandleOnEvent` and `HandleExecuteCommand`, see
[`examples/mqtt-device-driver`](examples/mqtt-device-driver)).

A trigger needs `devices.read`: the host delivers device-state events to it only when its
granted permissions include `devices.read`, and only for the device types the grant covers. A
trigger without that grant is armed but never receives an event, and the host logs a warning when
it arms it.

> **`on_event` and `execute` must not block.** The host calls your handler once per event and you must return
> promptly: no loops, no sleeps, no long-running or blocking I/O. The host owns the connection or subscription and the
> event loop, so your guest is a quick reaction: parse the event, call host imports, return. The host delivers one
> event at a time per instance and gives each a 10 second timeout. A handler that exceeds it is cancelled and the
> event may be dropped.

### Notification-sink world

```go
package main

import "github.com/reeve-iot/reeve/sdk/go/reeve"

//go:wasmexport describe
func describe() int32 {
	d := reeve.NewDescriptor(reeve.KindNotificationSink, "My Notifier").
		WithCategory("notification").
		WithConfigSchema(reeve.ConfigField{Name: "url", Label: "Webhook URL", Type: "text", Required: true}).
		WithRequestedPermissions("http.outbound")
	return reeve.Describe(d)
}

//go:wasmexport send
func send() int32 {
	return reeve.HandleSend(func(in reeve.NotificationInput) error {
		_, err := reeve.HTTPFetch(reeve.HTTPRequest{
			Method:  "POST",
			URL:     "https://hooks.example.test/notify",
			Headers: map[string]string{"content-type": "application/json"},
			Body:    []byte(`{"title":"` + in.Title + `"}`),
		})
		return err // ok=0, error=error-set + 1, handled by HandleSend
	})
}

//go:wasmexport test
func test() int32 {
	return reeve.HandleTest(func() []reeve.ChannelTestResult {
		return []reeve.ChannelTestResult{{ChannelName: "http", Success: true}}
	})
}

func main() {}
```

### Workflow-block world

```go
//go:wasmexport describe
func describe() int32 {
	d := reeve.NewDescriptor(reeve.KindBlock, "Adder").AddBlock(reeve.WorkflowBlock{
		BlockTypeID: "acme.math.add",
		DisplayName: "Add",
		Inputs:      []reeve.PortDef{{Name: "a", DisplayName: "A", ValueType: "Number", IsRequired: true}, {Name: "b", DisplayName: "B", ValueType: "Number", IsRequired: true}},
		Outputs:     []reeve.PortDef{{Name: "sum", DisplayName: "Sum", ValueType: "Number"}},
		IsIdempotent: true,
	})
	return reeve.Describe(d)
}

//go:wasmexport execute
func execute() int32 {
	return reeve.HandleExecute(func(ex reeve.BlockExecution) (map[string]any, error) {
		var a, b float64
		_ = json.Unmarshal(ex.Inputs["a"], &a)
		_ = json.Unmarshal(ex.Inputs["b"], &b)
		return map[string]any{"sum": a + b}, nil
	})
}
```

## Host-capability API

Every wrapper performs the alloc / call / read / free memory dance, parses the
response envelope, and maps `ok:false` to an idiomatic `error`. Base64 wire framing
for binary payloads is handled internally.

| Function | Permission gate | Go wrapper |
| --- | --- | --- |
| `log` | baseline | `reeve.Log(level, msg)` (+ `LogInfo`/`LogWarn`/`LogErr`/`LogDebugf`/`LogTracef`) |
| `secret_protect` | baseline | `reeve.SecretProtect([]byte) ([]byte, error)` |
| `secret_unprotect` | baseline | `reeve.SecretUnprotect([]byte) ([]byte, error)` |
| `audit_write` | baseline | `reeve.AuditWrite(reeve.AuditEntry) error` |
| `issue_raise` | baseline | `reeve.IssueRaise(reeve.Issue) error` |
| `issue_clear` | baseline | `reeve.IssueClear(code) error` |
| `device_emit_state` | baseline | `reeve.DeviceEmitState(deviceSourceID, stateJSON string) error` |
| `device_emit_availability` | baseline | `reeve.DeviceEmitAvailability(deviceSourceID string, online bool) error` |
| `device_emit_removed` | baseline | `reeve.DeviceEmitRemoved(deviceSourceID string) error` |
| `mqtt_publish` | `mqtt.outbound` | `reeve.MqttPublish(topic, payload string, qos uint8, retain bool) error` |
| `http_fetch` | `http.outbound` | `reeve.HTTPFetch(reeve.HTTPRequest) (*reeve.HTTPResponse, error)` |
| `devices_list` | `devices.read` | `reeve.DevicesList() ([]json.RawMessage, error)` |
| `devices_get` | `devices.read` | `reeve.DevicesGet(id) (json.RawMessage, error)` |
| `devices_control` | `devices.control` | `reeve.DevicesControl(id, cmd) (json.RawMessage, error)` |
| `device_meta_get` | `devices.read` | `reeve.DeviceMetaGet(deviceID string) (json.RawMessage, error)` |
| `device_meta_set` | `devices.read` | `reeve.DeviceMetaSet(deviceID string, metadata json.RawMessage) error` |
| `device_meta_delete` | `devices.read` | `reeve.DeviceMetaDelete(deviceID string) error` |
| `scenes_list` | `scenes.control` | `reeve.ScenesList() ([]json.RawMessage, error)` |
| `scenes_activate` | `scenes.control` | `reeve.ScenesActivate(sceneID string) error` |
| `settings_get` | `settings` | `reeve.SettingsGet(integrationKey, settingKey string) (*string, error)` |
| `settings_set` | `settings` | `reeve.SettingsSet(integrationKey, settingKey, value string) error` |
| `storage_get` | `storage` | `reeve.StorageGet(key string) ([]byte, error)` |
| `storage_put` | `storage` | `reeve.StoragePut(key string, data []byte) error` |
| `storage_delete` | `storage` | `reeve.StorageDelete(key string) (bool, error)` |
| `storage_exists` | `storage` | `reeve.StorageExists(key string) (bool, error)` |
| `cache_get` | `cache` | `reeve.CacheGet(key string) (string, bool, error)` |
| `cache_set` | `cache` | `reeve.CacheSet(key, value string, ttlSeconds uint64) error` |
| `cache_remove` | `cache` | `reeve.CacheRemove(key string) error` |
| `cache_get_delete` | `cache` | `reeve.CacheGetDelete(key string) (string, bool, error)` |
| `plugins_get_peers` | `plugins.invoke` | `reeve.PluginsGetPeers() ([]json.RawMessage, error)` |
| `plugins_invoke` | `plugins.invoke` | `reeve.PluginsInvoke(pluginTypeID, payload, instanceID string) (string, error)` |
| `users_push_list` | `users.push` | `reeve.UsersPushList(userID string) ([]json.RawMessage, error)` |
| `users_push_delete` | `users.push` | `reeve.UsersPushDelete(deviceID string) error` |
| `oauth_client_get_token` | `oauth.client` | `reeve.OAuthClientGetToken(pluginInstanceID string) (*reeve.OAuthClientTokenSet, error)` |

Device payloads (`TypedDeviceSummary` / `TypedDeviceDetail` /
`CanonicalDeviceCommandRequest` / `DeviceCommandResponse`), scene payloads
(`SceneSummary`), peer plugin refs (`PeerPluginRef`), and push device payloads
(`PushDeviceInfo`) are large canonical contracts for which the host is the schema
authority, so they cross as raw `json.RawMessage` — decode them into your own structs.

### Error handling

A `permission_denied` envelope (when a gated permission was not granted, or a
device is out of scope) is mapped to a `*reeve.Error` you can branch on:

```go
resp, err := reeve.HTTPFetch(req)
if err != nil {
	if reeve.IsPermissionDenied(err) {
		reeve.LogWarn("missing permission: " + reeve.PermissionCode(err))
	}
	// or: errors.Is(err, reeve.ErrPermissionDenied)
	return err
}
```

`*reeve.Error.Reason` is one of `permission_denied`, `invalid_request`,
`host_error`, `not_supported`. `PermissionCode` carries the gated permission code on
denial.

## Example

[`examples/notification-webhook`](./examples/notification-webhook) is a complete
notification-sink that POSTs the notification through the gated `http_fetch`
capability. Build it:

```sh
cd examples/notification-webhook
tinygo build -o notification-webhook.wasm -target=wasip1 -buildmode=c-shared -no-debug .
```

The example uses a `replace` directive so it builds against the SDK source in this
repository. Remove it to build against the version `go get` fetches.

[`examples/peer-service`](./examples/peer-service) is the peer-RPC producer counterpart:
a notification-sink that exposes itself to peers via
`descriptor.ExposePeerCall()` and exports `handle_peer_call`, so a peer holding the
`plugins.invoke` permission can call it by plugin type id and get a string reply.

```go
func descriptor() *reeve.PluginDescriptor {
	return reeve.NewDescriptor(reeve.KindNotificationSink, "Peer Service (Go)").ExposePeerCall()
}

//go:wasmexport handle_peer_call
func handle_peer_call() int32 {
	return reeve.HandlePeerCall(func(callerPluginTypeID, payload string) (string, error) {
		return `{"ok":true}`, nil // payload/reply are an opaque contract between the two plugins
	})
}
```

To call a peer from the other side, use `reeve.PluginsGetPeers()` to discover instances and
`reeve.PluginsInvoke(pluginTypeID, payload, instanceID)` to invoke one (`instanceID` `""`
targets the only instance; pass a specific id to disambiguate when more than one runs).

## Testing

The pure response-envelope decoding and error mapping are unit-testable on the host
(no wasm runtime needed):

```sh
go test ./reeve/...
```

The host-import wiring (`hostcall.go`, `capabilities.go`, `http.go`, `devices.go`,
`deviceevents.go`, `devicemeta.go`, `scenes.go`, `settings.go`, `storage.go`,
`cache.go`, `plugins.go`, `userspush.go`, `oauth.go`, `exports.go`) is constrained
to wasm build tags, so it is excluded from host test builds and only compiled by
TinyGo for `wasip1`.

## ABI version

This SDK tracks the `reeve:plugin` ABI by major version, and `reeve.AbiVersion` is the exact world version it targets
(`1.0.0`). The host loads only modules whose manifest `abiVersion` has the host's ABI major version (1) and refuses
every other major version. The rule is in the
[WIT README](https://github.com/reeve-iot/reeve/blob/main/wit/README.md#versioning).

- A minor or patch release adds host functions or optional fields and stays compatible. A new `plugin-kind` also counts
  as additive.
- A major release removes or renames a host function or changes the envelope incompatibly.

## Licence

MIT, see [`LICENSE`](./LICENSE).
