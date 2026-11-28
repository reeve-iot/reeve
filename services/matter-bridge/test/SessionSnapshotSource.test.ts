import { SessionProtocol } from "@reeve-iot/workload-client";
import { describe, expect, it, vi } from "vitest";

import {
  DEFAULT_SNAPSHOT_TIMEOUT_MS,
  readJpegSize,
  SessionSnapshotSource,
  SnapshotTimeoutError,
} from "../src/bridge/SessionSnapshotSource.js";
import { MatterBridgeDataKinds } from "../src/session/frames.js";
import type { MatterBridgeSnapshotRequest } from "../src/protocol/index.js";
import { FakeSessionPublisher } from "./sessionFakes.js";

const JPEG_4x2 = new Uint8Array([
  0xff, 0xd8,
  0xff, 0xc0, 0x00, 0x11, 0x08, 0x00, 0x02, 0x00, 0x04, 0x03, 0x01, 0x11, 0x00, 0x02, 0x11, 0x01,
  0x03, 0x11, 0x01,
  0xff, 0xd9,
]);
const JPEG_4x2_BASE64 = Buffer.from(JPEG_4x2).toString("base64");

function build(newCorrelationId = () => "corr-1"): { source: SessionSnapshotSource; publisher: FakeSessionPublisher } {
  const publisher = new FakeSessionPublisher();
  return { source: new SessionSnapshotSource({ publisher, newCorrelationId }), publisher };
}

function requestOf(publisher: FakeSessionPublisher): MatterBridgeSnapshotRequest {
  const sent = publisher.withDataKind(MatterBridgeDataKinds.SnapshotRequest);
  expect(sent).toHaveLength(1);
  const read = SessionProtocol.tryReadData<MatterBridgeSnapshotRequest>(
    sent[0]!,
    MatterBridgeDataKinds.SnapshotRequest,
  );
  expect(read.isSuccess).toBe(true);
  return read.payload!;
}

describe("SessionSnapshotSource", () => {
  it("sends the request UP tagged matterBridgeSnapshotRequest and resolves with the frame and its real size", async () => {
    const { source, publisher } = build();
    const pending = source.capture("a3deaf28-4248-48ab-9729-780b16e5d03c", 2);

    const request = requestOf(publisher);
    expect(request.logicalDeviceId).toBe("a3deaf28-4248-48ab-9729-780b16e5d03c");
    expect(request.fabricIndex).toBe(2);

    source.handleResponse({ correlationId: request.correlationId, success: true, dataBase64: JPEG_4x2_BASE64 });

    const frame = await pending;
    expect(Array.from(frame.data)).toEqual(Array.from(JPEG_4x2));
    expect(frame.data).toBeInstanceOf(Buffer);
    expect({ width: frame.width, height: frame.height }).toEqual({ width: 4, height: 2 });
    expect(source.inFlight).toBe(0);
  });

  it("a backend failure rejects with the reason it gave", async () => {
    const { source, publisher } = build();
    const pending = source.capture("dev-1");
    const { correlationId } = requestOf(publisher);

    source.handleResponse({
      correlationId,
      success: false,
      errorCode: "NoSnapshot",
      errorMessage: "This camera has no snapshot",
    });

    await expect(pending).rejects.toThrow("This camera has no snapshot");
  });

  it("bytes that are not a describable JPEG reject rather than reaching the controller", async () => {
    const { source, publisher } = build();
    const pending = source.capture("dev-1");
    const { correlationId } = requestOf(publisher);

    source.handleResponse({ correlationId, success: true, dataBase64: Buffer.from("not an image").toString("base64") });

    await expect(pending).rejects.toThrow(/not a JPEG/);
  });

  it("no live session fails the capture immediately instead of waiting out the timeout", async () => {
    const publisher = new FakeSessionPublisher();
    publisher.accept = false;
    const source = new SessionSnapshotSource({ publisher, newCorrelationId: () => "corr-1" });

    await expect(source.capture("dev-1")).rejects.toThrow(/no live bridge session/);
    expect(source.inFlight).toBe(0);
  });

  it("silence rejects with a timeout", async () => {
    vi.useFakeTimers();
    try {
      const { source } = build();
      const pending = source.capture("dev-1");
      const assertion = expect(pending).rejects.toBeInstanceOf(SnapshotTimeoutError);
      await vi.advanceTimersByTimeAsync(DEFAULT_SNAPSHOT_TIMEOUT_MS + 1);
      await assertion;
    } finally {
      vi.useRealTimers();
    }
  });

  it("a duplicate answer after settle is dropped", async () => {
    const { source, publisher } = build();
    const pending = source.capture("dev-1");
    const { correlationId } = requestOf(publisher);

    source.handleResponse({ correlationId, success: true, dataBase64: JPEG_4x2_BASE64 });
    await pending;
    expect(() => source.handleResponse({ correlationId, success: false, errorCode: "Unreachable" })).not.toThrow();
  });

  it("cancelAll rejects everything in flight so shutdown cannot hang", async () => {
    const { source } = build();
    const pending = source.capture("dev-1");
    source.cancelAll("bridge shutting down");
    await expect(pending).rejects.toThrow(/cancelled/);
  });
});

describe("readJpegSize", () => {
  it("reads the dimensions off the first Start-Of-Frame marker", () => {
    expect(readJpegSize(JPEG_4x2)).toEqual({ width: 4, height: 2 });
  });

  it("returns undefined for something that is not a JPEG, and for a JPEG with no frame header", () => {
    expect(readJpegSize(new Uint8Array([0x89, 0x50, 0x4e, 0x47]))).toBeUndefined();
    expect(readJpegSize(new Uint8Array([0xff, 0xd8, 0xff, 0xd9]))).toBeUndefined();
  });
});
