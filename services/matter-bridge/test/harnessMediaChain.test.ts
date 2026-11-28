import { afterEach, describe, expect, it, vi } from "vitest";

import { BackendCameraStream } from "../src/bridge/BackendCameraStream.js";
import type { MediaTicket, MediaTicketSource } from "../src/bridge/MediaTicketSource.js";
import { SessionMediaTicketSource } from "../src/bridge/SessionMediaTicketSource.js";
import { Fmp4Demuxer, type H264Sample } from "../src/media/fmp4.js";
import { MatterBridgeCommandKinds } from "../src/session/frames.js";
import { SessionBridgeClient } from "../src/session/SessionBridgeClient.js";
import type {
  MatterBridgeExposeSnapshot,
  MatterBridgeMediaTicketResponse,
} from "../src/protocol/index.js";
import { startFakeBackend, type FakeBackend } from "./e2e/fake-backend/fake-backend.mjs";

const INSTANCE = "1f7a9c3e-5b62-4d08-9e14-6a0b8d2c4f51";
const TOKEN = "rwt_media_chain_test_token";
const FABRIC_INDEX = 3;
const SAMPLES_WANTED = 12;

async function until(pred: () => boolean, what: string, timeoutMs = 10_000): Promise<void> {
  await vi.waitFor(
    () => {
      if (!pred()) throw new Error(`timeout waiting for ${what} (${timeoutMs}ms)`);
    },
    { timeout: timeoutMs, interval: 25 },
  );
}

describe("the harness media chain — ticket, route, fMP4, demuxer", () => {
  let backend: FakeBackend | undefined;
  let client: SessionBridgeClient | undefined;

  afterEach(async () => {
    await client?.stop();
    client = undefined;
    await backend?.close();
    backend = undefined;
  });

  async function connect(): Promise<{ tickets: SessionMediaTicketSource; cameraId: string }> {
    backend = await startFakeBackend({ instanceId: INSTANCE, token: TOKEN, wsPort: 0, httpPort: 0 });

    let cameraId: string | undefined;
    let tickets!: SessionMediaTicketSource;

    client = new SessionBridgeClient({
      gatewayUrl: `${backend.wsUrl}/ws/workloads/${INSTANCE}`,
      token: TOKEN,
      instanceId: INSTANCE,
      appVersion: "0.0.0-test",
      specHash: "test-spec-hash",
      onInboundCommand: (commandKind, payloadJson) => {
        if (commandKind === MatterBridgeCommandKinds.ExposeSnapshot) {
          const snapshot = JSON.parse(payloadJson ?? "{}") as MatterBridgeExposeSnapshot;
          cameraId = snapshot.devices?.find((d) => d.deviceType === "Camera")?.logicalDeviceId;
        }
        if (commandKind === MatterBridgeCommandKinds.MediaTicketResponse) {
          tickets.handleResponse(JSON.parse(payloadJson ?? "{}") as MatterBridgeMediaTicketResponse);
        }
      },
      onCommandResponse: () => {},
    });
    tickets = new SessionMediaTicketSource({ publisher: client });
    client.start();

    await until(() => cameraId !== undefined, "the expose snapshot to name a camera");
    return { tickets, cameraId: cameraId as string };
  }

  async function pull(
    stream: BackendCameraStream,
    deviceId: string,
    wanted: number,
  ): Promise<{ samples: H264Sample[]; demuxer: Fmp4Demuxer }> {
    const handle = await stream.open(deviceId, FABRIC_INDEX);
    const demuxer = new Fmp4Demuxer();
    const samples: H264Sample[] = [];
    try {
      for await (const chunk of handle.chunks) {
        samples.push(...demuxer.push(chunk));
        if (samples.length >= wanted) {
          break;
        }
      }
    } finally {
      handle.close();
    }
    return { samples, demuxer };
  }

  it("carries a camera's video from the backend route into decodable H.264 samples", async () => {
    const { tickets, cameraId } = await connect();
    const stream = new BackendCameraStream({
      tickets,
      backendUrl: backend!.httpUrl,
      gatewayToken: TOKEN,
    });

    const { samples, demuxer } = await pull(stream, cameraId, SAMPLES_WANTED);

    expect(samples.length).toBeGreaterThanOrEqual(SAMPLES_WANTED);
    expect(demuxer.halted).toBe(false);
    expect(demuxer.parameters?.sps.length).toBe(1);
    expect(demuxer.parameters?.lengthSizeMinusOne).toBe(3);
    expect(samples[0]?.isKeyFrame).toBe(true);
    for (let index = 1; index < samples.length; index++) {
      expect(samples[index]!.timestampTicks).toBeGreaterThan(samples[index - 1]!.timestampTicks);
    }
  });

  it("spends exactly the ticket it was issued, for the device the backend named", async () => {
    const { tickets, cameraId } = await connect();
    const stream = new BackendCameraStream({
      tickets,
      backendUrl: backend!.httpUrl,
      gatewayToken: TOKEN,
    });

    await pull(stream, cameraId, SAMPLES_WANTED);

    const issued = backend!.mediaTicketRequests();
    expect(issued).toHaveLength(1);
    expect(issued[0]!.logicalDeviceId).toBe(cameraId);
    expect(issued[0]!.fabricIndex).toBe(FABRIC_INDEX);

    const served = backend!.mediaStreamRequests();
    expect(served).toHaveLength(1);
    expect(served[0]!.status).toBe(200);
    expect(served[0]!.path).toBe("/media/matter-bridge/stream");
    expect(served[0]!.ticketPresented).toBe(issued[0]!.ticket);
    expect(served[0]!.logicalDeviceId).toBe(cameraId);
  });

  it("puts BOTH credentials in headers and nothing in the query string", async () => {
    const { tickets, cameraId } = await connect();
    const stream = new BackendCameraStream({
      tickets,
      backendUrl: backend!.httpUrl,
      gatewayToken: TOKEN,
    });

    await pull(stream, cameraId, SAMPLES_WANTED);

    const served = backend!.mediaStreamRequests()[0]!;
    expect(served.queryString).toBe("");
    expect(served.bearerValid).toBe(true);
    expect(served.ticketPresented).not.toBeNull();
    expect(served.accept).toBe("video/mp4");
  });

  it("releases the stream when the bridge hangs up mid-flight", async () => {
    const { tickets, cameraId } = await connect();
    const stream = new BackendCameraStream({
      tickets,
      backendUrl: backend!.httpUrl,
      gatewayToken: TOKEN,
    });

    await pull(stream, cameraId, SAMPLES_WANTED);

    await until(() => backend!.openStreamCount() === 0, "the backend to see the stream close");
    const served = backend!.mediaStreamRequests()[0]!;
    expect(served.closed).toBe(true);
    expect(served.reason).toBe("client-closed");
    expect(served.fragmentsServed).toBeGreaterThan(1);
    expect(served.bytesServed).toBeGreaterThan(0);
  });

  it("is refused when the ticket is not one the backend issued, and gives back the reason", async () => {
    const { cameraId } = await connect();
    const forged: MediaTicketSource = {
      request: (): Promise<MediaTicket> =>
        Promise.resolve({
          ticket: "not-a-ticket-this-backend-minted",
          streamPath: "/media/matter-bridge/stream",
          expiresAtUtc: undefined,
        }),
    };
    const stream = new BackendCameraStream({
      tickets: forged,
      backendUrl: backend!.httpUrl,
      gatewayToken: TOKEN,
    });

    await expect(stream.open(cameraId, FABRIC_INDEX)).rejects.toThrow(/403.*ticket-invalid/s);

    expect(backend!.mediaTicketRequests()).toHaveLength(0);
    expect(backend!.mediaStreamRequests()[0]!.status).toBe(403);
    expect(backend!.openStreamCount()).toBe(0);
  });
});
