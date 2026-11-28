import { afterEach, describe, expect, it, vi } from "vitest";
import { SessionProtocol, type AdapterCommandResponse } from "@reeve-iot/workload-client";

import { SessionBridgeClient } from "../src/session/SessionBridgeClient.js";
import { MatterBridgeCommandKinds, MatterBridgeDataKinds } from "../src/session/frames.js";
import type {
  MatterBridgeCanonicalCommand,
  MatterBridgeCommissioningState,
  MatterBridgeExposeSnapshot,
  MatterBridgeStateMessage,
} from "../src/protocol/index.js";
import { startFakeBackend, type FakeBackend } from "./e2e/fake-backend/fake-backend.mjs";

const INSTANCE = "8f1d6c2a-0b44-4f7e-9a31-2c5d7e0a1b93";
const TOKEN = "rwt_harness_test_token";

interface Inbound {
  commandKind: string;
  payloadJson: string | undefined;
}

async function until(pred: () => boolean, what: string, timeoutMs = 10_000): Promise<void> {
  await vi.waitFor(
    () => {
      if (!pred()) throw new Error(`timeout waiting for ${what} (${timeoutMs}ms)`);
    },
    { timeout: timeoutMs, interval: 25 },
  );
}

function decode<T>(payloadJson: string | undefined): T {
  return JSON.parse(payloadJson ?? "{}") as T;
}

describe("e2e harness fake backend — the session plane, both directions", () => {
  let backend: FakeBackend | undefined;
  let client: SessionBridgeClient | undefined;

  afterEach(async () => {
    await client?.stop();
    client = undefined;
    await backend?.close();
    backend = undefined;
  });

  async function connectBridge(options: { token?: string; heartbeatSeconds?: number } = {}): Promise<{
    inbound: Inbound[];
    responses: AdapterCommandResponse[];
  }> {
    backend = await startFakeBackend({
      instanceId: INSTANCE,
      token: TOKEN,
      wsPort: 0,
      httpPort: 0,
      ...(options.heartbeatSeconds === undefined ? {} : { heartbeatSeconds: options.heartbeatSeconds }),
    });
    const inbound: Inbound[] = [];
    const responses: AdapterCommandResponse[] = [];
    client = new SessionBridgeClient({
      gatewayUrl: `${backend.wsUrl}/ws/workloads/${INSTANCE}`,
      token: options.token ?? TOKEN,
      instanceId: INSTANCE,
      appVersion: "0.0.0-test",
      specHash: "test-spec-hash",
      onInboundCommand: (commandKind, payloadJson) => {
        inbound.push({ commandKind, payloadJson });
      },
      onCommandResponse: (response) => {
        responses.push(response);
      },
    });
    client.start();
    return { inbound, responses };
  }

  it("accepts the bridge's HELLO and its (empty) snapshot", async () => {
    await connectBridge();
    await until(() => backend!.snapshots().length === 1, "the client's snapshot");
    expect(backend!.sessionCount()).toBe(1);
    expect(backend!.helloFrames()).toHaveLength(1);
    expect(backend!.helloFrames()[0]?.instanceId).toBe(INSTANCE);
    expect(backend!.snapshots()[0]).toEqual({ devices: [], states: [] });
  });

  it("refuses a connection whose bearer token is not the one it minted", async () => {
    await connectBridge({ token: "rwt_wrong" });
    await until(() => backend!.rejectedConnections() > 0, "the backend to refuse the token");
    expect(backend!.sessionCount()).toBe(0);
  });

  it("pushes the 6-device expose snapshot DOWN as a COMMAND once the session is up", async () => {
    const { inbound } = await connectBridge();
    await until(
      () => inbound.some((c) => c.commandKind === MatterBridgeCommandKinds.ExposeSnapshot),
      "an expose.snapshot COMMAND",
    );
    const frame = inbound.find((c) => c.commandKind === MatterBridgeCommandKinds.ExposeSnapshot)!;
    const snapshot = decode<MatterBridgeExposeSnapshot>(frame.payloadJson);
    expect(snapshot.devices).toHaveLength(6);
    expect(snapshot.devices.map((d) => d.friendlyName)).toContain("E2E On/Off Light");
    expect(snapshot.devices.map((d) => d.deviceType)).toContain("Camera");
    for (const device of snapshot.devices) {
      expect(device.availabilityDescriptor.capabilities.length).toBeGreaterThan(0);
    }
  });

  it("answers a bridge-originated canonical command and reflects the new state back DOWN", async () => {
    const { inbound, responses } = await connectBridge();
    await until(
      () => inbound.some((c) => c.commandKind === MatterBridgeCommandKinds.ExposeSnapshot),
      "an expose.snapshot COMMAND",
    );
    const lightId = backend!.deviceIds()[0]!;

    const command: MatterBridgeCanonicalCommand = {
      correlationId: "2c9a51e6-7f3b-4c8d-91a0-6b5e4d3c2a10",
      logicalDeviceId: lightId,
      fabricIndex: 1,
      request: { deviceType: "Light", values: [{ key: "light.isOn", kind: "Toggle", boolValue: true }] },
    };
    expect(
      client!.publishData(SessionProtocol.createData(command, MatterBridgeDataKinds.CanonicalCommand)),
      "the DATA frame was accepted by the live transport",
    ).toBe(true);

    await until(() => backend!.recorded().length > 0, "a recorded canonical command");
    const [recordedCommand] = backend!.recorded();
    expect(recordedCommand?.kind).toBe("canonical");
    expect(recordedCommand?.logicalDeviceId).toBe(lightId);

    await until(() => responses.length > 0, "a command response");
    expect(responses[0]?.correlationId).toBe(command.correlationId);
    expect(responses[0]?.success).toBe(true);

    await until(
      () =>
        inbound.some(
          (c) =>
            c.commandKind === MatterBridgeCommandKinds.State &&
            decode<MatterBridgeStateMessage>(c.payloadJson).logicalDeviceId === lightId,
        ),
      "a state COMMAND for the commanded device",
    );
    const state = inbound
      .filter((c) => c.commandKind === MatterBridgeCommandKinds.State)
      .map((c) => decode<MatterBridgeStateMessage>(c.payloadJson))
      .findLast((s) => s.logicalDeviceId === lightId)!;
    expect(state.canonicalState["light.isOn"]).toEqual({ kind: "Toggle", toggle: true });
  });

  it("does not echo heartbeats, so the session does not melt a CPU doing nothing", async () => {
    await connectBridge({ heartbeatSeconds: 1 });
    await until(() => backend!.snapshots().length === 1, "the session to finish its handshake");
    await new Promise((r) => setTimeout(r, 1_500));

    const before = backend!.framesSent();
    await new Promise((r) => setTimeout(r, 1_500));
    const sent = backend!.framesSent() - before;

    expect(sent, `backend sent ${sent} frames in 1.5s of an idle session`).toBeLessThan(20);
  });

  it("forwards a control open-window as a commissioning-request COMMAND", async () => {
    const { inbound } = await connectBridge();
    await until(() => backend!.snapshots().length === 1, "the session to finish its handshake");

    const response = await fetch(`${backend!.httpUrl}/control`, {
      method: "POST",
      headers: { "content-type": "application/json" },
      body: JSON.stringify({ action: "open-window" }),
    });
    expect(response.status).toBe(200);

    await until(
      () => inbound.some((c) => c.commandKind === MatterBridgeCommandKinds.CommissioningRequest),
      "a commissioning.request COMMAND",
    );
    const frame = inbound.find((c) => c.commandKind === MatterBridgeCommandKinds.CommissioningRequest)!;
    expect(decode<{ action: string }>(frame.payloadJson).action).toBe("open-window");
  });

  it("surfaces the bridge's commissioning state on the control plane, so the harness can read the code", async () => {
    await connectBridge();
    await until(() => backend!.snapshots().length === 1, "the session to finish its handshake");

    const commissioning: MatterBridgeCommissioningState = {
      commissioned: false,
      windowOpen: true,
      vendorId: 0xfff1,
      productId: 0x8000,
      windowKind: "initial",
      manualPairingCode: "34970112332",
      qrCodePayload: "MT:TEST",
    };
    client!.publishData(SessionProtocol.createData(commissioning, MatterBridgeDataKinds.Commissioning));

    await vi.waitFor(
      async () => {
        const body = (await (await fetch(`${backend!.httpUrl}/state`)).json()) as {
          commissioning?: { manualPairingCode?: string };
        };
        expect(body.commissioning?.manualPairingCode).toBe("34970112332");
      },
      { timeout: 10_000, interval: 25 },
    );
  });
});
