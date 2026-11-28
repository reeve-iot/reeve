# reeve-plugin-sdk (Python)

Guest SDK for authoring **sandboxed, capability-gated WASM plugins** for the
[Reeve](https://github.com/reeve-iot/reeve) home-automation platform, in Python,
targeting the `reeve:plugin@1.0.0` ABI.

A Reeve WASM plugin is an [Extism](https://extism.org) module. The host links
capability functions under the `extism:host/user` namespace and exchanges
camelCase JSON over the Extism byte-buffer ABI. This SDK wraps that raw contract
in idiomatic Python:

- typed host-capability wrappers that **return the value on a granted call** and
  **raise `reeve.PermissionDenied` on an ungranted one** (distinguishable via
  `is_permission_denied(e)` / `e.permission_code`);
- a typed `PluginDescriptor` builder for `describe()`;
- export runners (typed input/output shapes) for all six worlds —
  **workflow-block**, **notification-sink**, **http-endpoint**, **trigger**,
  **mqtt-subscriber**, and **device-driver**;
- a **scaffolder** that generates the one file extism-py must see by hand (see
  [The key model](#the-key-model-why-you-scaffold)).

The canonical WIT contract-of-record ships in this package at
[`wit/reeve-plugin.wit`](wit/reeve-plugin.wit), a copy of
[`../../wit/reeve-plugin.wit`](../../wit/reeve-plugin.wit).

---

## Install

Two pieces: the **pure-Python library** (importable, what your callbacks use) and
the **build toolchain** (turns your entry file into a `.wasm`).

### Library

The library is installed from this repository:

```sh
pip install "git+https://github.com/reeve-iot/reeve.git@v1.0.0#subdirectory=sdk/python"
# or, from a checkout:
pip install ./sdk/python
```

This installs `import reeve_plugin` plus the `reeve-plugin` CLI (scaffolder). It is
pure Python with no native extensions, so it installs on any platform. It is needed
both at author time and on the `PYTHONPATH` at compile time.

### Build toolchain

You also need the [extism Python PDK](https://github.com/extism/python-pdk)
compiler and Binaryen:

- **extism-py** — prebuilt **v0.1.5** (`linux-x64`). It freezes a CPython
  interpreter together with your code into a single `.wasm`.
- **Binaryen 116** — provides `wasm-merge` + `wasm-opt`, which extism-py invokes.

> **GLIBC ≥ 2.39 required.** The prebuilt `extism-py` v0.1.5 `linux-x64` binary
> links `GLIBC_2.39`. Use a **Debian trixie** (glibc 2.41) or other glibc ≥ 2.39
> base — Debian bookworm (2.36) aborts with `version 'GLIBC_2.39' not found`.

**Reproducible (recommended): the Dockerized toolchain.**
[`tools/Dockerfile.extism-py`](tools/Dockerfile.extism-py) pins the exact
extism-py + Binaryen versions on a `python:3.12-slim-trixie` base:

```sh
docker build -t reeve-extism-py -f sdk/python/tools/Dockerfile.extism-py sdk/python/tools
```

**Local install (for iterating).** Install the two prebuilt binaries onto a
glibc ≥ 2.39 host:

```sh
# extism-py v0.1.5
curl -fsSL -o /tmp/extism-py.tgz \
  https://github.com/extism/python-pdk/releases/download/v0.1.5/extism-py-x86_64-linux-v0.1.5.tar.gz
tar xzf /tmp/extism-py.tgz -C /tmp
sudo install -m755 /tmp/extism-py/bin/extism-py /usr/local/bin/extism-py
sudo cp -r /tmp/extism-py/share/extism-py /usr/local/share/extism-py

# Binaryen 116 (wasm-merge + wasm-opt) onto PATH
curl -fsSL -o /tmp/binaryen.tgz \
  https://github.com/WebAssembly/binaryen/releases/download/version_116/binaryen-version_116-x86_64-linux.tar.gz
sudo tar xzf /tmp/binaryen.tgz -C /opt
export PATH="/opt/binaryen-version_116/bin:$PATH"

extism-py --version && wasm-opt --version
```

---

## The key model: why you scaffold

This differs from the Rust and Go SDKs, and you need to understand it before you build anything.

extism-py scans only the entry `plugin.py`'s top-level definitions for the
`@extism.import_fn` host-import stubs and the `@extism.plugin_fn` exports. It does
not follow your imports. So those decorated `def`s must be top-level in your
entry file — they cannot hide inside the `reeve_plugin` library where, in Rust
or Go, the equivalent linkage lives in the SDK.

The SDK resolves this split:

- **The SDK generates that boilerplate.** `reeve-plugin scaffold <world>` emits a
  complete entry file: every `@import_fn` host stub, one `reeve.bind_host_imports(globals())`
  call, and the `@plugin_fn` export one-liners — all delimited by a
  `GENERATED — do not edit` block.
- **You fill in the callbacks.** Below the generated block are small `_describe`,
  `_send`, `_on_event`, … skeletons. Fill those in; that's where your logic goes.
- **All real logic and types come from `import reeve_plugin`.** The typed wrappers
  (`reeve.http_fetch`, `reeve.PluginDescriptor`, `reeve.HostError`, …) live in the
  library and are perfectly importable from the entry file (and from your own
  modules). The generated stubs are pure glue; the library is the SDK.

`bind_host_imports(globals())` is what closes the gap: it captures every top-level
`__host_<op>` stub from your entry file into a registry, and the library wrappers
reach the host through it. Without that one call, every gated wrapper raises
`SdkError("host import '<op>' is not declared in the entry file")`.

---

## Build

The flow is **scaffold → edit → compile**:

```sh
# 1. Generate the entry file for your world
python -m reeve_plugin scaffold notification-sink -o plugin.py
#    (or, via the installed script:  reeve-plugin scaffold notification-sink -o plugin.py)

# 2. Edit the _callback skeletons below the GENERATED block — leave the block alone

# 3. Compile to wasm, with the SDK importable on PYTHONPATH
PYTHONPATH=/path/to/reeve-plugin-sdk/src extism-py plugin.py -o plugin.wasm
```

(If you `pip install`ed the SDK into the same interpreter extism-py uses, you can
drop the `PYTHONPATH`; the explicit form is the robust one for the Docker
toolchain and from a source checkout.)

Using the Dockerized toolchain image instead:

```sh
docker run --rm -v "$PWD:/work" -w /work reeve-extism-py \
  sh -c 'PYTHONPATH=/work/src extism-py plugin.py -o plugin.wasm'
```

The output `plugin.wasm` is the `moduleAssetName` you reference from your
`reeve-plugin.json` manifest. The repo also ships
[`tools/build-wasm.sh`](tools/build-wasm.sh) (`build-wasm.sh <entry.py> <out.wasm>`),
which sets `PYTHONPATH` to the bundled SDK source for you.

### Worlds and their exports

`scaffold <world>` accepts one of these six worlds; each generates the listed
exports (`describe` is always present):

| World | `world` argument | Exports |
|---|---|---|
| Workflow block | `workflow-block` | `describe`, `execute` |
| Notification sink | `notification-sink` | `describe`, `send`, `test`, `handle_peer_call` |
| HTTP endpoint | `http-endpoint` | `describe`, `handle_request`, `handle_peer_call` |
| Trigger | `trigger` | `describe`, `on_event` |
| MQTT subscriber | `mqtt-subscriber` | `describe`, `on_event`, `handle_peer_call` |
| Device driver | `device-driver` | `describe`, `on_event`, `execute`, `handle_peer_call` |

A trigger needs `devices.read`: the host delivers device-state events to it only
when its granted permissions include `devices.read`, and only for the device
types the grant covers. A trigger without that grant is armed but never receives
an event, and the host logs a warning when it arms it.

> **`on_event` and `execute` must not block.** The host-push worlds (`trigger`, `mqtt-subscriber`,
> `device-driver`) call your handler once per event and you must return promptly: no loops, no sleeps, no
> long-running or blocking I/O. The host owns the connection or subscription and the event loop, so your guest is a
> quick reaction: parse the event, call host imports, return. The host delivers one event at a time per instance and
> gives each a 10 second timeout. A handler that exceeds it is cancelled and the event may be dropped. A fired
> trigger's downstream workflow runs under the host's lifetime, not your budget.
>
> The `execute` export means two different things by world: a **workflow-block**
> `execute` runs a `{blockTypeId, inputs}` block transform, whereas a
> **device-driver** `execute` receives the raw canonical
> `{deviceSourceId, deviceType, values}` command and ignores its return value — the
> scaffolder wires the correct runner for each.

---

## What you write

A scaffolded `notification-sink` entry file (the GENERATED block trimmed to two
representative stubs for brevity — the real file lists every host op):

```python
"""Reeve notification-sink plugin (reeve:plugin@1.0.0).

Generated by ``reeve-plugin scaffold notification-sink``.  The block marked
GENERATED wires the host imports + exports that extism-py must see in
this file — do not edit it.  Put your logic in the _callbacks below
(or import it from your own modules).
"""
import extism
import reeve_plugin as reeve

# ============================= GENERATED — do not edit =============================
@extism.import_fn("extism:host/user", "log")
def __host_log(level: int, message: str): ...

@extism.import_fn("extism:host/user", "http_fetch")
def __host_http_fetch(req: str) -> str: ...

# ... (every baseline + gated host op stubbed the same way) ...

reeve.bind_host_imports(globals())

@extism.plugin_fn
def describe():
    reeve.exports.handle_describe(_describe)

@extism.plugin_fn
def send():
    reeve.exports.handle_send(_send)

@extism.plugin_fn
def test():
    reeve.exports.handle_test(_test)

@extism.plugin_fn
def handle_peer_call():
    reeve.exports.handle_peer_call(_handle_peer_call)
# ========================== end GENERATED ==========================

import json

# ---- everything below is yours to edit (or import from your own modules) ----

def _describe():
    return reeve.PluginDescriptor.notification_sink(
        "HTTP Webhook Notifier (Python)",
        description="Delivers notifications to an HTTP webhook.",
        category="notification",
        config_schema=[reeve.ConfigField.text("url", "Webhook URL", True)],
        requested_permissions=["http.outbound"],
    )

def _send(input_str):
    notification = json.loads(input_str or "{}")
    body = json.dumps({"title": notification.get("title", "")}).encode()
    request = reeve.HttpRequest.post(
        "https://hooks.example.test/notify",
        body=body,
        headers={"Content-Type": "application/json"},
    )
    response = reeve.http_fetch(request)          # gated by http.outbound
    if not response.is_success():
        raise reeve.HostError(f"webhook returned HTTP {response.status}")
```

Two rules:

1. **Never edit the GENERATED block.** Regenerate it with the scaffolder if the
   world's contract changes. It is pure host-import + export glue.
2. **Callbacks (and only callbacks) are yours.** Author logic and types may live in
   your own importable modules — import them into the entry file and call them from
   the `_callbacks`. The library does the rest.

---

## Host-capability API

The capability surface is flattened onto the `reeve_plugin` package namespace, so
you call `reeve.http_fetch(...)`, `reeve.cache_get(...)`, etc. Baseline functions
([`host.py`](src/reeve_plugin/host.py)) are always available; gated functions
([`capabilities.py`](src/reeve_plugin/capabilities.py)) require the named permission
grant — an ungranted call raises `reeve.PermissionDenied`.

Base64 on the wire (secrets, HTTP/storage bodies) is handled internally — you pass
and receive raw `bytes`. Device, scene, and push payloads are large canonical JSON
contracts for which the host is the schema authority, so they cross verbatim as
parsed JSON values (`dict`/`list`) — decode them as you see fit.

| Function | Host fn | Permission gate | Returns |
|---|---|---|---|
| `reeve.log(level, message)` | `log` | baseline | `None` (fire-and-forget) |
| `reeve.secret_protect(data: bytes)` | `secret_protect` | baseline | `bytes` (opaque blob) |
| `reeve.secret_unprotect(protected: bytes)` | `secret_unprotect` | baseline | `bytes` (plaintext) |
| `reeve.audit_write(action, entity_type, entity_id?, metadata?)` | `audit_write` | baseline | `None` |
| `reeve.issue_raise(code, severity, message, fix_hint?, repair_flow_id?, metadata?)` | `issue_raise` | baseline | `None` |
| `reeve.issue_clear(code)` | `issue_clear` | baseline | `None` |
| `reeve.device_emit_discovered(discovered: dict)` | `device_emit_discovered` | baseline | `None` |
| `reeve.device_emit_state(device_source_id, state_json)` | `device_emit_state` | baseline | `None` |
| `reeve.device_emit_availability(device_source_id, online: bool)` | `device_emit_availability` | baseline | `None` |
| `reeve.device_emit_removed(device_source_id)` | `device_emit_removed` | baseline | `None` |
| `reeve.http_fetch(request: HttpRequest)` | `http_fetch` | `http.outbound` | `HttpResponse` |
| `reeve.devices_list()` | `devices_list` | `devices.read` | `list` |
| `reeve.devices_get(device_id)` | `devices_get` | `devices.read` | `Optional[Any]` |
| `reeve.devices_control(device_id, command: dict)` | `devices_control` | `devices.control` | `Any` |
| `reeve.device_meta_get(device_id)` | `device_meta_get` | `devices.read` | `Optional[dict]` |
| `reeve.device_meta_set(device_id, metadata: dict)` | `device_meta_set` | `devices.read` | `None` |
| `reeve.device_meta_delete(device_id)` | `device_meta_delete` | `devices.read` | `None` |
| `reeve.scenes_list()` | `scenes_list` | `scenes.control` | `list` |
| `reeve.scenes_activate(scene_id)` | `scenes_activate` | `scenes.control` | `None` |
| `reeve.settings_get(integration_key, setting_key)` | `settings_get` | `settings` | `Optional[str]` |
| `reeve.settings_set(integration_key, setting_key, value?)` | `settings_set` | `settings` | `None` |
| `reeve.storage_get(key)` | `storage_get` | `storage` | `Optional[bytes]` |
| `reeve.storage_put(key, data: bytes)` | `storage_put` | `storage` | `None` |
| `reeve.storage_delete(key)` | `storage_delete` | `storage` | `bool` |
| `reeve.storage_exists(key)` | `storage_exists` | `storage` | `bool` |
| `reeve.cache_get(key)` | `cache_get` | `cache` | `Optional[str]` |
| `reeve.cache_set(key, value, ttl_seconds=0)` | `cache_set` | `cache` | `bool` |
| `reeve.cache_remove(key)` | `cache_remove` | `cache` | `bool` |
| `reeve.cache_get_delete(key)` | `cache_get_delete` | `cache` | `Optional[str]` |
| `reeve.mqtt_publish(topic, payload="", qos=0, retain=False)` | `mqtt_publish` | `mqtt.outbound` | `bool` |
| `reeve.plugins_get_peers()` | `plugins_get_peers` | `plugins.invoke` | `list` |
| `reeve.plugins_invoke(plugin_type_id, payload, instance_id?)` | `plugins_invoke` | `plugins.invoke` | `str` |
| `reeve.users_push_list(user_id)` | `users_push_list` | `users.push` | `list` |
| `reeve.users_push_delete(device_id)` | `users_push_delete` | `users.push` | `None` |
| `reeve.oauth_client_get_token(plugin_instance_id)` | `oauth_client_get_token` | `oauth.client` | `Optional[str]` |

> `reeve.log` is special: it bypasses the envelope ABI and calls the raw
> `(level: int, message: str)` host import directly (fire-and-forget). Levels are
> the .NET `LogLevel` ordinals — constants `reeve.TRACE`/`DEBUG`/`INFO`/`WARN`/
> `ERROR`/`CRITICAL` (0–5).
>
> The HTTP-endpoint world is itself gated by the `http.endpoints` permission
> (declared in the manifest); it is the world activation, not a callable wrapper.

`HttpRequest` ([`http.py`](src/reeve_plugin/http.py)) has `.get(url, headers?, timeout_ms?)`
and `.post(url, body=b"", headers?, timeout_ms?)` constructors; `HttpResponse`
exposes `.status`, `.headers`, `.body` (bytes), `.is_success()` (2xx) and
`.text(encoding="utf-8")`.

---

## Error handling

All host-call failures are subclasses of `reeve.HostError`
([`errors.py`](src/reeve_plugin/errors.py)):

| Class | Envelope `error` | Meaning |
|---|---|---|
| `PermissionDenied` | `permission_denied` | gated capability called without the grant |
| `InvalidRequest` | `invalid_request` | host rejected the request as malformed |
| `HostFailure` | `host_error` | host capability threw unexpectedly |
| `NotSupported` | `not_supported` | recognised but unimplemented in this ABI |
| `SdkError` | (none) | guest-side encode/decode/binding failure |

A **granted** call returns the value; an **ungranted** one raises
`PermissionDenied`, whose `.permission_code` carries the missing permission code:

```python
import reeve_plugin as reeve

try:
    resp = reeve.http_fetch(reeve.HttpRequest.get("https://api.example/health"))
    # use resp.status, resp.body, resp.text(), ...
except reeve.PermissionDenied as e:
    # e.permission_code == "http.outbound"; reeve.is_permission_denied(e) is True
    reeve.log(reeve.WARN, f"missing permission: {e.permission_code}")
except reeve.HostError as e:
    # InvalidRequest / HostFailure / NotSupported / SdkError, or an unknown reason
    reeve.log(reeve.ERROR, str(e))
```

`reeve.is_permission_denied(e)` is the predicate form when you only need to branch
on the denial. The base `HostError` carries `.error` (the machine reason),
`.code`/`.permission_code` (on denial), and `.message` (the human text).

---

## Example: notification-webhook (end to end)

[`examples/notification-webhook`](examples/notification-webhook/) is a complete,
buildable notification-sink. It
delivers each notification by POSTing it through the gated `http.outbound`
capability:

- **`reeve-plugin.json`** declares `loader: "wasm"`,
  `moduleAssetName: "notification-webhook.wasm"`, `abiVersion: "1.0.0"`, and
  `permissions: ["http.outbound"]`.
- **`_describe`** returns a `notification_sink` descriptor with a `url`
  `ConfigField` and `requested_permissions=["http.outbound"]`.
- **`_send`** parses the `{title, message}` input, POSTs it as JSON via
  `reeve.http_fetch`, and raises on a non-2xx response — a delivery failure the
  host records.
- **`_test`** does a probe POST and returns a single-channel
  `[{"channelName": "http", "success": bool, "errorMessage"?: str}]` result (a bare
  JSON array — the host deserializes `test` output as a list directly).

Build it:

```sh
PYTHONPATH=src extism-py examples/notification-webhook/plugin.py \
  -o examples/notification-webhook/notification-webhook.wasm
```

The repo bundles four more worlds to copy from:
[`workflow-block-hello`](examples/workflow-block-hello/),
[`http-endpoint`](examples/http-endpoint/),
[`mqtt-device-driver`](examples/mqtt-device-driver/) (typed canonical-switch
discovery + `mqtt_publish`), and [`peer-service`](examples/peer-service/) (peer-RPC
producer).

---

## Peer RPC (`plugins.invoke`)

One plugin can call another at runtime through the host. The call is an **opaque
string RPC**: you pass a target **plugin type id** + a **string payload** and get a
**string** back. The host neither defines nor inspects the payload/reply — the
serialization and meaning are a contract **between the two plugins**.

**Expose** (producer — opt in; no permission needed, just set the flag and export
the handler). In `describe()`:

```python
def _describe():
    return reeve.PluginDescriptor.notification_sink("Peer Service (Python)").expose_peer_call()
```

…and fill the scaffolded `handle_peer_call` callback. The host hands it the caller
identity and the opaque payload:

```python
def _handle_peer_call(caller_type_id, caller_instance_id, payload):
    # payload/reply are an OPAQUE contract between the two plugins
    return json.dumps({"echo": payload}, separators=(",", ":"))
```

**Consume** (caller — needs the `plugins.invoke` grant):

```python
peers = reeve.plugins_get_peers()                                  # list of {instanceId, pluginTypeId}
reply = reeve.plugins_invoke("acme.spotify", '{"op":"now-playing"}')  # -> str
# instance_id narrows when more than one instance of the type runs:
reply = reeve.plugins_invoke("acme.spotify", "...", instance_id="...")
```

Errors mirror the family: `not_supported` when no peer-callable instance of the
type runs; `invalid_request` when the type has more than one instance and no
`instance_id` was given. See [`examples/peer-service`](examples/peer-service/).

---

## Testing

The pure-Python logic — request encode / response-envelope decode, the descriptor
wire shape, the capability wrappers (via a fake host registry), the export runners
(via a swappable I/O shim), the scaffolder output — is unit-testable on the host
with **no wasm runtime**:

```sh
cd sdk/python
PYTHONPATH=src python3 -m pytest -q
```

The wrappers are tested by binding a fake `__host_<op>` registry, so both the
granted (value) and denied (`PermissionDenied`) paths are exercised without a real
host.


---

## ABI version

This package targets `reeve:plugin@1.0.0`, and `describe()` reports `schemaVersion = "1.0.0"`
(`reeve_plugin.ABI_VERSION`). The host loads only modules whose manifest `abiVersion` has its own major version (1) and
refuses every other major version. The versioning rules are in the
[WIT README](https://github.com/reeve-iot/reeve/blob/main/wit/README.md#versioning). The contract is the bundled
`wit/reeve-plugin.wit`, also published as `ghcr.io/reeve-iot/reeve-wit`.

---

## Caveats

- **Multi-MB `.wasm`.** extism-py freezes a CPython interpreter into the module, so
  even a small plugin is several megabytes — a heavier cold-start than the Rust or
  Go lanes. That is fine for **control-plane plugins** (notifications, endpoints,
  triggers, device drivers) where the per-event work dwarfs startup; reach for Rust
  or Go if cold-start size is critical.
- **Pure-Python dependencies only.** The frozen interpreter cannot load native
  CPython extensions (anything with a compiled `.so`). Vendor pure-Python code; for
  anything that would otherwise need a native dependency, go through a host
  capability (e.g. `http_fetch`) instead.

---

## Licence

MIT, see [LICENSE](LICENSE).
