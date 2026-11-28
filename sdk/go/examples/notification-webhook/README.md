# Example: HTTP Webhook Notifier (Go)

A complete Reeve **notification-sink** WASM plugin written in Go. On `send` it POSTs
the notification to a webhook through the capability-gated `http_fetch` host import
(granted by the `http.outbound` permission). This is a Go port of the reference Rust
example (`sdk/rust/examples/notification-webhook`).

## Build

```sh
tinygo build -o notification-webhook.wasm -target=wasip1 -buildmode=c-shared -no-debug .
```

The resulting `notification-webhook.wasm` is the `moduleAssetName` referenced by
[`reeve-plugin.json`](./reeve-plugin.json).

> This module builds **only with TinyGo** — the host-capability calls are linked
> against Extism host imports unavailable to the standard `go build` toolchain.

## Wire contract (reeve:plugin@1.0.0, notification-sink world)

| Export | Input | Output |
| --- | --- | --- |
| `describe` | — | a `PluginDescriptor` (kind = `notificationSink`) |
| `send` | `{ title, message, level?, userId? }` | ok = return 0 / failure = error-set + return 1 |
| `test` | — | `[ { channelName, success, errorMessage? } ]` |

## Notes

- The example builds against the SDK source via the `replace` directive in
  `go.mod`. Remove it to build against the published module
  (`github.com/reeve-iot/reeve/sdk/go@main`, or a commit of the release you target).
- The webhook URL is hard-coded in the example; a production plugin reads it from the config field declared in
  `describe`.
