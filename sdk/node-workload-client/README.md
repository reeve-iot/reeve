# @reeve-iot/workload-client

Session client for the Reeve workload gateway, for writing Node.js sidecars (device adapters) that connect to a
Reeve instance the way the built-in .NET adapters do.

It is a TypeScript port of the .NET `Reeve.Adapters.Protocol` `WorkloadSessionClient`. The client owns the session
lifecycle, so a sidecar only implements a small owner interface and publishes data:

- connects a WebSocket transport to `wss://…/ws/workloads/{instanceId}` with the credential in the
  `Authorization: Bearer <rwt_…>` header (never the query string);
- sends **HELLO** `{ instanceId, appVersion, specHash, protocol:{version,minSupported}, apiSchema? }` and
  awaits **HELLO_ACK** (negotiated `heartbeatSeconds`, `sessionId`);
- pushes a full-state **SNAPSHOT before any incremental DATA** on every (re)connect (snapshot-on-reconnect —
  reconnection is *resync, not replay*), split over as many SNAPSHOT frames as keep each one within the
  gateway's frame limit (`MAX_FRAME_BYTES`, 1 MiB of UTF-8 JSON; a larger frame closes the session). A single
  device or state entry that cannot fit a frame on its own fails the session with `SnapshotEntryTooLargeError`
  (reported to `onSessionFaulted`) before anything is sent;
- self-**heartbeats** at the negotiated cadence and answers server heartbeats;
- **acks + de-dupes** inbound frames (`messageId`, at-least-once), routes **COMMAND → COMMAND_RESPONSE**,
  and reconnects on `reauth`/`close`;
- **reconnects** with exponential backoff + full jitter (start ~500 ms, cap 30 s), reset by a session that served for
  the cap or ended on a gateway CLOSE frame;
- has a bounded outbound queue (1024 frames, drop-on-full; a fresh snapshot follows once the backlog drains).
- bounds inbound transport buffering by pausing socket reads at 64 queued frames / 256 KiB and resuming
  below 16 frames / 64 KiB; it closes only past 1024 frames / 4 MiB, and caps each inbound message at 4 MiB.

> **Scope:** the generic workload protocol only: the three generic DATA messages (`state`, `discovered`, `health`),
> snapshot, command and response, and control frames. Sidecars layer adapter-specific message types on top.

The wire format is byte-compatible with the .NET client (the same `/ws/workloads/{instanceId}`
gateway serves both): camelCase envelope `{ messageId, type, payload?, dataKind? }`, `type` and `dataKind` as
stable camelCase **strings** (never integer ordinals), `dataKind ∈ {state,discovered,health}` only on DATA
frames. This is verified by cross-language tests (see [Wire conformance](#wire-conformance)).

---

## Installation

```bash
npm install @reeve-iot/workload-client
```

The package is published on [npmjs.com](https://www.npmjs.com/package/@reeve-iot/workload-client). It depends on [`ws`](https://github.com/websockets/ws) `^8` and needs Node.js 18 or newer.

---

## Usage

For workloads that receive the host CA list, call `applyTrustedCaCertificates()` first in `main`, before opening any TLS connection. This includes the gateway connection. The call reads `REEVE_TRUSTED_CA_CERTIFICATES`, adds its PEM certificates to Node's default roots, and leaves the defaults in place. An empty or unset variable does nothing. Invalid PEM throws `CaCertificateError`.

The call needs both `tls.getCACertificates` (Node v22.15 / v23.10) and `tls.setDefaultCACertificates` (Node v22.19 / v24.5). Node 22.15–22.18 has only the first API and also throws `CaCertificateError` for a non-empty variable. The package still supports Node ≥ 18 for workloads that do not use this optional call.

The call applies to the current thread only. Worker threads must call it themselves before opening TLS connections.

```ts
import { applyTrustedCaCertificates } from '@reeve-iot/workload-client';

async function main(): Promise<void> {
  applyTrustedCaCertificates();
  // Create clients and connect only after trust is configured.
}

void main();
```

```ts
import {
  WorkloadSessionClient,
  type WorkloadSessionOwner,
  type SnapshotPayload,
  type AdapterCommand,
  type AdapterCommandResponse,
} from '@reeve-iot/workload-client';

// Your sidecar's device model provides the snapshot and handles commands.
const owner: WorkloadSessionOwner = {
  buildSnapshot(): SnapshotPayload {
    return {
      devices: [{ externalId: 'dev-1', vendor: 'acme', friendlyName: 'Lamp' }],
      states: [{ externalId: 'dev-1', telemetry: { on: true } }],
    };
  },
  handleCommand(command: AdapterCommand): AdapterCommandResponse {
    // ... actuate the device ...
    return { correlationId: command.correlationId, success: true };
  },
};

const client = new WorkloadSessionClient({
  gatewayUrl: process.env.REEVE_GATEWAY_URL!, // wss://…/ws/workloads/{instanceId}
  token: process.env.REEVE_WORKLOAD_TOKEN!, // rwt_…
  instanceId: process.env.REEVE_INSTANCE_ID!, // GUID; must match the URL + token binding
  appVersion: '1.0.0',
  specHash: process.env.REEVE_SPEC_HASH!,
  // The payload dialect the plugin module and this sidecar speak to each other. The backend injects it from
  // `workloads[].extensions.reeve.apiSchema`, so pass it through. It is undefined when the manifest declares
  // none, and then gates nothing. It is not `protocol`, the session envelope spoken to the gateway.
  apiSchema: process.env.REEVE_API_SCHEMA,
  owner,
  observer: {
    onSessionEstablished: () => console.log('session up'),
    onReconnectScheduled: (attempt, delayMs) => console.log(`reconnect #${attempt} in ${delayMs}ms`),
  },
});

client.start();

// Publish the three generic DATA messages. Non-blocking; returns false if the outbound queue is full
// (dropped — a fresh snapshot follows once the backlog drains).
client.publishState({ externalId: 'dev-1', telemetry: { on: false } });
client.publishDiscovered({ externalId: 'dev-2', vendor: 'acme' });
client.publishHealth({
  adapterType: 'my-adapter',
  instanceId: process.env.REEVE_INSTANCE_ID!,
  status: 'Online',
  version: '1.0.0',
  capabilities: ['switch'],
});

// Every publish method throws when its payload cannot be serialized.
// A kind private to your plugin. Best-effort: no snapshot carries it, so re-publish a kind that holds current
// state from observer.onSnapshotSent, which runs after every connect and every repair snapshot.
client.publishData({ status: 'online' }, 'my-adapter.radio-health');

// On shutdown:
await client.stop();
```

### Public API

| Export | Purpose |
| --- | --- |
| `WorkloadSessionClient` | The session client. `start()`, `stop()`, `publishState/Discovered/Health()`, `publishData(payload, dataKind)`, `runAsync(signal)`. |
| `WorkloadSessionClientOptions` | Constructor options (gateway URL, token, instance, versions, owner, tuning + injectable seams). |
| `WorkloadSessionOwner` | Your sidecar implements `buildSnapshot()` + `handleCommand()`. |
| `WorkloadSessionObserver` | Optional lifecycle callbacks (established / snapshot / reconnect / reauth / close). |
| `WorkloadClientTransport`, `WorkloadClientTransportFactory` | Transport seam (inject a mock for tests). |
| `WsWorkloadClientTransport`, `WsWorkloadClientTransportFactory` | Production `ws` transport (bearer header; re-reads the token per connect for reauth). |
| `SessionProtocol` | Frame construction + (de)serialization + safe parsing (never throws). |
| `SessionEnvelope`, `SessionFrameType`, `SessionDataKind`, `SessionParseError` | Wire types. |
| `ReconnectBackoff`, `MessageDeduplicator` | Backoff (full jitter) + at-least-once de-dup primitives. |
| `applyTrustedCaCertificates` | Add trusted CA certificates to Node's default roots. |
| Payload models | `HelloFrame`, `HelloAckFrame`, `DeviceStateMessage`, `DiscoveredDeviceMessage`, `AdapterHealthMessage`, `AdapterCommand`, `AdapterCommandResponse`, `SnapshotPayload`, … |

### Testability

Transport, inter-attempt delay, heartbeat delay, and the backoff jitter sample are all injectable
(`transportFactory`, `delay`, `heartbeatDelay`, `backoffSample`), so the whole client can be unit-tested against an
in-memory mock gateway with no real socket and no real sleeps. See `tests/` for the pattern.

---

## Wire conformance

The client's wire bytes are checked against the .NET serializer:

- `npm run test:conformance` runs a small .NET harness (`tools/dotnet-wire-conformance`) that serializes each generic
  frame with the `Reeve.Adapters.Protocol.SessionProtocol.Serialize` the gateway uses, and asserts the TypeScript
  output matches field for field (ignoring only the random `messageId`).
- The same harness can start the `Reeve.Adapters.Protocol.MockGateway` (Kestrel), and the client then connects over a
  real WebSocket: HELLO, HELLO_ACK, snapshot, DATA, ack.

Both need a `dotnet` SDK and the repository's .NET protocol project, and skip themselves otherwise. `npm test` runs
only the fast in-memory unit suite.

---

## Scripts

| Script | What it does |
| --- | --- |
| `npm run build` | `tsc` → `dist/` (ESM + `.d.ts`). |
| `npm test` | Fast in-memory unit suite (protocol, backoff, de-dup, client). |
| `npm run test:conformance` | Cross-language wire-compat + live-socket e2e vs the real .NET gateway (needs `dotnet`). |
| `npm run test:all` | Everything (`RUN_DOTNET_CONFORMANCE=1`). |
| `npm run lint` | Type-check the whole package (`tsc --noEmit`). |
| `npm pack` | Produce the package tarball (`dist`, `src`, `README`, `LICENSE`). |

## Licence

MIT.
