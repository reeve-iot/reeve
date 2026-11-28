# Matter-bridge e2e commissioning harness

A real-controller commissioning harness for the `reeve-matter-bridge` sidecar. It brings up a
self-contained Matter ecosystem in Docker and drives the sidecar through the **9 conformance cases**
of the bridge's conformance suite, using a **real CHIP controller**
(`python-matter-server`) — not a mock.

The fake backend is the gateway server the sidecar dials out to, and the orchestrator drives it over an HTTP control
plane. A readiness gate asserts that the sidecar established a session (`MATTER_E2E_NO_SESSION` when it did not).

## What it is

```
        ws://127.0.0.1:8188/ws/workloads/{instanceId}   (WS session plane)
  ┌───────────────┐   COMMAND: expose.snapshot, state   ┌────────────────────┐
  │ fake-reeve-   │ ─────────────────────────────────▶  │  reeve-matter-     │
  │ backend       │ ◀─────────────────────────────────  │  bridge (REAL)     │
  │ (gateway      │   DATA: matterBridgeCanonicalCommand │  matter.js node    │
  │  server)      │         matterBridgeCommissioning    └─────────┬──────────┘
  └───────────────┘         matterBridgeFabricList                 │ Matter-over-IP
        ▲ HTTP :8189                                       mDNS + IPv6 (host net)
        │ /ready /state /recorded /control                         ▼
  ┌─────┴───────────────┐                              ┌────────────────────────┐
  │ orchestrator        │  WebSocket :5580 / :5581     │ python-matter-server   │
  │ (vitest, this repo) │ ────────────────────────────▶│ x2 (real CHIP ctrl)    │
  └─────────────────────┘                              └────────────────────────┘
```

The sidecar is the **client** here: it dials out to the gateway URL with `Authorization: Bearer rwt_…`,
exactly as it does against the real backend. The orchestrator can neither see nor join that socket, so it
observes and drives through the fake backend's HTTP control plane.

Components (see `docker-compose.e2e.yml`):

| Service | Image | Role |
|---|---|---|
| `fake-backend` | the sidecar image (`fake-backend.mjs`) | the workload-gateway **server** + a stand-in for `MatterBridgeIntegrationHost`: pushes a 5-device expose snapshot (on/off light, dimmable light, temperature sensor, door lock, window cover) and per-device state as COMMAND frames, answers Matter-originated DATA with an Accepted `MatterBridgeCommandResponse`, keeps the latest commissioning state + fabric list, and serves the HTTP control plane |
| `matter-bridge` | built from `services/matter-bridge/Dockerfile` | **the real sidecar** under test |
| `matter-server`, `matter-server-2` | `ghcr.io/home-assistant-libs/python-matter-server:stable` | **the real CHIP controller** (HA-style); the 2nd instance is the multi-admin 2nd fabric |

The controller is **python-matter-server**, the same CHIP-based controller Home Assistant uses. It is
driven over its JSON-over-WebSocket API (`commission_with_code`, `read_attribute`,
`send_device_command`, `open_commissioning_window`, `remove_node`).

### The control plane (`HarnessBackend.ts` ↔ `fake-backend.mjs`)

| Route | Purpose |
|---|---|
| `GET /ready` | `{ ready, devices, sessions }` — `sessions > 0` means the sidecar is connected |
| `GET /state` | `{ sessions, commissioning, fabrics, recordedCount }` — where the pairing code and fabric count are read |
| `GET /recorded` | every Matter-originated command the backend received, in arrival order |
| `POST /control` | `open-window`, `remove-fabric`, `set-availability` |

The fake backend holds the latest commissioning state and fabric list in memory, and every read is a poll.

### Proven without Docker, too

`test/harnessGateway.test.ts` (in the hermetic `npm test` suite) runs the **real** `SessionBridgeClient`
against the **real** fake backend over a loopback socket and asserts both directions of the protocol: the HELLO
handshake, a 401 for a wrong bearer token, the expose snapshot going down, a canonical command being
recorded + answered + reflected back, and the commissioning state reaching the control plane. That
part of the harness is covered by a test that needs no IPv6, no mDNS and no CHIP stack, and it runs on every pull
request.

## The 9 cases (orchestrator: `commission.e2e.test.ts`)

1. **commission** the bridge (open a window → manual code → `commission_with_code`)
2. **OnOff** round-trip (on/off light → `OnOff.On` → `light.isOn` recorded → read-after-write)
3. **dimmable** round-trip (`LevelControl.MoveToLevelWithOnOff` → `light.brightness` recorded)
4. **sensor read** (`TemperatureMeasurement.MeasuredValue` reflects the backend's 21.5 °C)
5. **lock** round-trip (`DoorLock.LockDoor`/`UnlockDoor` → `lock.lockState` locked/unlocked)
6. **cover** round-trip (`WindowCovering.GoToLiftPercentage` → `cover.position`)
7. **multi-admin** — a 2nd controller joins via a **fresh** single-use ECM code (a new fabric)
8. **RemoveFabric** — drop the 2nd fabric; the fabric list shrinks back to one
9. **reachability flip** — backend marks a device Offline → `BridgedDeviceBasicInformation.reachable`
   goes false

## Running it

```bash
# from services/matter-bridge
npm ci                    # required on the host, see below
npm run e2e               # = bash test/e2e/run-e2e.sh
```

Run `npm ci` on the host first. The stack runs in containers, but the vitest orchestrator and the controller
readiness probe run on the host out of `services/matter-bridge`. The probe is `node -e 'require("ws")'`, which throws
without `node_modules`, so a healthy `python-matter-server` would be reported as `MATTER_E2E_NO_CONTROLLER` after 120 s.
`run-e2e.sh` checks this before the image build and stops with `MATTER_E2E_DEPS_MISSING`.

The sidecar image build installs `@reeve-iot/workload-client` from npmjs.com and needs BuildKit (the script sets
`DOCKER_BUILDKIT=1`).

`run-e2e.sh`:

1. **IPv6 pre-flight.** Matter-over-IP needs a usable, non-loopback IPv6 address + mDNS. If none is
   present it **skips the suite with `MATTER_E2E_NO_IPV6`** (exit 0, the vitest suite prints a loud
   SKIP) — never a silent green, never a false failure.
2. **host dependency pre-flight** (`MATTER_E2E_DEPS_MISSING`) — asserts `vitest` and `ws` are installed in
   `services/matter-bridge`, before the multi-minute image build and before any readiness probe,
3. builds the sidecar image (`reeve-matter-bridge:e2e`), forwarding the registry credential,
4. `docker compose up` the stack (everything on `network_mode: host` for IPv6/mDNS on one segment),
5. waits for the fake backend **and for the sidecar's session against it**
   (`MATTER_E2E_NO_SESSION`), then for the controller WS (`MATTER_E2E_NO_CONTROLLER`),
6. runs the vitest orchestrator (`npm run test:e2e`),
7. tears the stack down (set `KEEP_STACK=1` to inspect).

### mDNS: what this harness actually needs from the host

Answered by packet capture on 2026-08-20, so it is measured rather than assumed. The host it was proven on
had **no global IPv6** (link-local only, `fe80::/10`), a running **`avahi-daemon` bound to 5353**, and four
addressed interfaces. Commissioning works there. Concretely:

- **No ULA/global IPv6 is required.** Matter discovery over `fe80::/10` is fine, provided
  `python-matter-server` gets `--primary-interface` so CHIP has a scope for link-local addresses —
  `run-e2e.sh` derives it from the default route. Without it CHIP logs `Using 'None' as primary interface`
  and fails every advertise with `Network is unreachable`.
- **Avahi does not have to be stopped.** matter.js binds 5353 with `SO_REUSEADDR` (not `SO_REUSEPORT`), so
  multicast is delivered to every joined socket; avahi, matter.js and both CHIP `minmdns` instances coexist
  in the host netns. This was verified with avahi running the whole time.
- **The bridge announces on every addressed interface**, because nothing pins it to one — see the
  `MATTER_BRIDGE_NETWORK_INTERFACE` note in `docker-compose.e2e.yml`. Harmless here, worth knowing on a
  multi-homed host.

If discovery ever fails again, capture before theorising:

```bash
docker run --rm --net=host --cap-add=NET_RAW alpine sh -c 'apk add -q tcpdump && tcpdump -i any -n -vv "udp port 5353"' | grep _matterc
```

A healthy bridge answers with `_matterc._udp.local. PTR <instance>._matterc._udp.local.` and a TXT carrying
`DT=14` (the Aggregator device type). **Zero packets from the bridge — not unanswered queries, but nothing at
all — means it never entered commissioning mode**, which is a bridge-side fault, not a network one; that is a
bridge-side fault.

Knobs: `MATTER_E2E_FORCE=1` (run even without detected IPv6), `KEEP_STACK=1` (leave the stack up),
`MATTER_E2E_GATEWAY_PORT` / `MATTER_E2E_CONTROL_PORT` (move off 8188/8189),
`MATTER_E2E_INSTANCE_ID` / `MATTER_E2E_WORKLOAD_TOKEN` (the harness identity; the token is generated
per run and is loopback-only — it exists so the bridge's `Authorization` header is actually exercised).

## Coverage and limits

The suite covers spec conformance against a real CHIP controller (HA-style): commissioning, the cluster
round-trips, multi-fabric, RemoveFabric and reachability. The mapper maths and the protocol parity tests run
separately in the Matter bridge unit tests and in `Reeve.MatterBridge.Protocol.Tests`.

It does not cover Apple Home, Google Home or Amazon Alexa. These closed ecosystems need real phones, hubs (Apple TV
or HomePod, Nest Hub, a Matter-capable Echo), the per-vendor "uncertified device" prompt and, for Google, the Home
Developer Console test-VID registration, none of which can be containerised. What each ecosystem shows is in
[Matter bridge](../../../../docs/operations/matter-bridge.md).

Commissioning needs a usable, non-loopback IPv6 address. Without one the run skips with `MATTER_E2E_NO_IPV6` instead of
reporting a false pass or failure. The services run with `network_mode: host`, so the vitest orchestrator must run on
the same host network. Inside a container with its own loopback the run skips with `MATTER_E2E_NO_SESSION` or
`MATTER_E2E_NO_CONTROLLER`.

A green run shows that the bridge speaks Matter correctly to a real CHIP controller.
