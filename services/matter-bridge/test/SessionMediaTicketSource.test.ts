import { describe, expect, it, vi } from "vitest";

import type { MatterBridgeMediaTicketResponse } from "../src/protocol/index.js";
import { MatterBridgeDataKinds } from "../src/session/frames.js";
import {
  MediaTicketTimeoutError,
  SessionMediaTicketSource,
} from "../src/bridge/SessionMediaTicketSource.js";
import { FakeSessionPublisher } from "./sessionFakes.js";

const DEVICE = "2f7c1e90-0000-4000-8000-000000000001";

function granted(correlationId: string): MatterBridgeMediaTicketResponse {
  return {
    correlationId,
    success: true,
    ticket: "a-signed-opaque-ticket",
    streamPath: "/media/matter-bridge/stream",
    expiresAtUtc: "2026-08-20T12:00:00.0000000Z",
  };
}

describe("SessionMediaTicketSource", () => {
  it("asks for the device it was told to expose, and stamps the fabric that asked", async () => {
    const publisher = new FakeSessionPublisher();
    const source = new SessionMediaTicketSource({
      publisher,
      newCorrelationId: () => "corr-1",
    });

    const pending = source.request(DEVICE, 3);
    source.handleResponse(granted("corr-1"));
    await pending;

    const sent = publisher.withDataKind(MatterBridgeDataKinds.MediaTicketRequest);
    expect(sent).toHaveLength(1);
    expect(sent[0]?.payload).toMatchObject({
      correlationId: "corr-1",
      logicalDeviceId: DEVICE,
      fabricIndex: 3,
    });
  });

  it("returns the ticket AND the path the backend named", async () => {
    const publisher = new FakeSessionPublisher();
    const source = new SessionMediaTicketSource({ publisher, newCorrelationId: () => "corr-1" });

    const pending = source.request(DEVICE, 1);
    source.handleResponse(granted("corr-1"));

    await expect(pending).resolves.toEqual({
      ticket: "a-signed-opaque-ticket",
      streamPath: "/media/matter-bridge/stream",
      expiresAtUtc: "2026-08-20T12:00:00.0000000Z",
    });
  });

  it("rejects with the backend's reason when permission is refused", async () => {
    const publisher = new FakeSessionPublisher();
    const source = new SessionMediaTicketSource({ publisher, newCorrelationId: () => "corr-1" });

    const pending = source.request(DEVICE, 1);
    source.handleResponse({
      correlationId: "corr-1",
      success: false,
      errorCode: "NoStream",
      errorMessage: "This device has no camera media.",
    });

    await expect(pending).rejects.toThrow("This device has no camera media.");
  });

  it("rejects a success the backend forgot to put a ticket in", async () => {
    const publisher = new FakeSessionPublisher();
    const source = new SessionMediaTicketSource({ publisher, newCorrelationId: () => "corr-1" });

    const pending = source.request(DEVICE, 1);
    source.handleResponse({ correlationId: "corr-1", success: true, streamPath: "/media/x" });

    await expect(pending).rejects.toThrow(/ticket/i);
  });

  it("rejects a success carrying no stream path", async () => {
    const publisher = new FakeSessionPublisher();
    const source = new SessionMediaTicketSource({ publisher, newCorrelationId: () => "corr-1" });

    const pending = source.request(DEVICE, 1);
    source.handleResponse({ correlationId: "corr-1", success: true, ticket: "t" });

    await expect(pending).rejects.toThrow(/path/i);
  });

  it("times out rather than leaving a Matter command handler waiting for ever", async () => {
    vi.useFakeTimers();
    try {
      const publisher = new FakeSessionPublisher();
      const source = new SessionMediaTicketSource({
        publisher,
        timeoutMs: 5000,
        newCorrelationId: () => "corr-1",
      });

      const pending = source.request(DEVICE, 1);
      const assertion = expect(pending).rejects.toThrow(MediaTicketTimeoutError);
      await vi.advanceTimersByTimeAsync(5000);
      await assertion;
    } finally {
      vi.useRealTimers();
    }
  });

  it("fails immediately when there is no live session to ask through", async () => {
    const publisher = new FakeSessionPublisher();
    publisher.accept = false;
    const source = new SessionMediaTicketSource({ publisher, newCorrelationId: () => "corr-1" });

    await expect(source.request(DEVICE, 1)).rejects.toThrow(/no live bridge session/i);
  });

  it("registers the waiter before the frame goes out", async () => {
    const source = new SessionMediaTicketSource({
      publisher: {
        publishData: () => {
          source.handleResponse(granted("corr-1"));
          return true;
        },
      },
      newCorrelationId: () => "corr-1",
    });

    await expect(source.request(DEVICE, 1)).resolves.toMatchObject({ ticket: "a-signed-opaque-ticket" });
  });

  it("drops a duplicate answer instead of throwing on the receive loop", async () => {
    const publisher = new FakeSessionPublisher();
    const source = new SessionMediaTicketSource({ publisher, newCorrelationId: () => "corr-1" });

    const pending = source.request(DEVICE, 1);
    source.handleResponse(granted("corr-1"));
    await pending;

    expect(() => source.handleResponse(granted("corr-1"))).not.toThrow();
  });

  it("cancels everything in flight on shutdown", async () => {
    const publisher = new FakeSessionPublisher();
    const source = new SessionMediaTicketSource({ publisher, newCorrelationId: () => "corr-1" });

    const pending = source.request(DEVICE, 1);
    expect(source.inFlight).toBe(1);
    source.cancelAll("bridge shutting down");

    await expect(pending).rejects.toThrow(/shutting down/);
    expect(source.inFlight).toBe(0);
  });
});
