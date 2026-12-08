# WASM test fixtures

These are pre-built WebAssembly modules that the WASM integration and e2e tests load through the real `libextism`
runtime. They are checked in as binaries so the tests need no WASM toolchain.

| Fixture | Kind | Used by |
|---|---|---|
| `workflow-block-hello.wasm` (+ `reeve-plugin.json`) | workflow-block (Rust, `languages/rust/examples/workflow-block-hello`) | `WasmWorkflowBlockEndToEndTests` |
| `notification-webhook.wasm` | notification-sink (Rust, `languages/rust/examples/notification-webhook`) | notification delivery e2e |
| `http-endpoint-echo.wasm` | http-endpoint (Rust, `languages/rust/examples/http-endpoint`) | endpoint routing e2e |
| `cache-probe.wasm` | capability probe (Rust, `languages/rust/examples/notification-cache-probe`) | cache capability e2e |
| `http-endpoint-cache-probe.wasm` | http-endpoint (Rust, `languages/rust/examples/http-endpoint-cache-probe`) | `ExtismWasmRuntimeEvictionTests` |
| `python-cache-probe.wasm` | notification-sink (Python, `languages/python/tools/probe/plugin.py`) | `WasmPythonCapabilityEndToEndTests` |
| `peer-service.wasm` | notification-sink and peer-RPC producer (Rust, `languages/rust/examples/peer-service`) | `WasmPeerCallE2ETests` |
| `switch-endpoint.wasm` | http-endpoint reporting a typed switch through `device-emit-*` (Rust, `languages/rust/examples/switch-endpoint`) | `WasmSwitchEndpointE2ETests`, `WasmSwitchEndpointCanonicalStateE2ETests`, roll harness |
| `go-switch-endpoint.wasm` | the same endpoint in Go/TinyGo (`languages/go/examples/switch-endpoint`), proving the Go SDK emits the same canonical record | `WasmSwitchEndpointE2ETests` |

## Rebuilding the fixtures

`rebuild.sh` in this directory rebuilds every fixture from its source in place and updates the `sha256` in
`reeve-plugin.json`. It needs `cargo` with the `wasm32-unknown-unknown` target, `perl` and Docker (for TinyGo
`tinygo/tinygo:0.44.0` and the Python toolchain image built from `languages/python/tools/Dockerfile.extism-py`):

```bash
backend/tests/Fixtures/wasm/rebuild.sh /path/to/reeve-sdk
```

The argument is a checkout of the `reeve-sdk` repository at the SDK version the host references; `REEVE_SDK_DIR` works too.

Rust builds remap the cargo, rustup and repository paths, so a module carries no paths from your machine; the script
fails if one does. Rust and Go builds are reproducible. `python-cache-probe.wasm` is not byte-for-byte reproducible,
because the extism-py toolchain embeds a snapshot of the interpreter.

Write new fixtures with one of the guest SDKs: [Rust](../../../../sdk/rust) (the reference), [Go](../../../../sdk/go)
or [Python](../../../../sdk/python), and add them to `rebuild.sh`. A Go entry point needs its
`//go:wasmexport <name>` directive and the `-buildmode=c-shared` reactor build. With `//export`, or without
`-buildmode=c-shared`, TinyGo builds a module whose exported calls panic.
