import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { SessionCommandSink } from "../src/bridge/SessionCommandSink.js";
import { CommandTimeoutError } from "../src/bridge/CommandSink.js";
import { MatterBridgeDataKinds } from "../src/session/frames.js";
import { SessionProtocol } from "@reeve-iot/workload-client";
import type {
  MatterBridgeCanonicalCommand,
  MatterBridgeCommandResponse,
} from "../src/protocol/index.js";
import { FakeSessionPublisher } from "./sessionFakes.js";

function command(correlationId: string): MatterBridgeCanonicalCommand {
  return {
    correlationId,
    logicalDeviceId: "aaaaaaaa-0000-0000-0000-000000000001",
    fabricIndex: 1,
    request: { deviceType: "Light", values: [{ key: "light.isOn", kind: "Toggle", boolValue: true }] },
  };
}

function response(correlationId: string, success: boolean): MatterBridgeCommandResponse {
  return { correlationId, success, status: success ? "Accepted" : "NotControllable" };
}

function makeSink(publisher: FakeSessionPublisher): SessionCommandSink {
  return new SessionCommandSink({ publisher });
}

describe("SessionCommandSink — correlation", () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  it("publishAndAwait sends DATA dataKind='matterBridgeCanonicalCommand' and resolves on the matching response", async () => {
    const publisher = new FakeSessionPublisher();
    const sink = makeSink(publisher);
    const pending = sink.publishAndAwait(command("c1"), 3000);

    const sent = publisher.withDataKind(MatterBridgeDataKinds.CanonicalCommand);
    expect(sent).toHaveLength(1);
    const read = SessionProtocol.tryReadData<MatterBridgeCanonicalCommand>(
      sent[0]!,
      MatterBridgeDataKinds.CanonicalCommand,
    );
    expect(read.isSuccess).toBe(true);
    expect(read.payload?.correlationId).toBe("c1");
    expect(read.payload?.answerWithinMs).toBe(3000);

    sink.handleResponse(response("c1", true));
    await expect(pending).resolves.toMatchObject({ correlationId: "c1", success: true });
    expect(sink.inFlight).toBe(0);
  });

  it("publishAndAwait REJECTS with CommandTimeoutError after the timeout", async () => {
    const publisher = new FakeSessionPublisher();
    const sink = makeSink(publisher);
    const pending = sink.publishAndAwait(command("c2"), 3000);
    const assertion = expect(pending).rejects.toBeInstanceOf(CommandTimeoutError);
    await vi.advanceTimersByTimeAsync(3000);
    await assertion;
    expect(sink.inFlight).toBe(0);
  });

  it("DE-DUPS a duplicate response (the first resolves; the second is dropped)", async () => {
    const publisher = new FakeSessionPublisher();
    const sink = makeSink(publisher);
    const pending = sink.publishAndAwait(command("c3"), 3000);
    sink.handleResponse(response("c3", true));
    expect(() => sink.handleResponse(response("c3", true))).not.toThrow();
    await expect(pending).resolves.toMatchObject({ correlationId: "c3" });
  });

  it("a late response after timeout is ignored (no unhandled rejection)", async () => {
    const publisher = new FakeSessionPublisher();
    const sink = makeSink(publisher);
    const pending = sink.publishAndAwait(command("c4"), 3000);
    const assertion = expect(pending).rejects.toBeInstanceOf(CommandTimeoutError);
    await vi.advanceTimersByTimeAsync(3000);
    await assertion;
    expect(() => sink.handleResponse(response("c4", true))).not.toThrow();
  });

  it("rejects a second publishAndAwait for an already-in-flight correlationId (no waiter leak)", async () => {
    const publisher = new FakeSessionPublisher();
    const sink = makeSink(publisher);
    const first = sink.publishAndAwait(command("c7"), 3000);
    await expect(sink.publishAndAwait(command("c7"), 3000)).rejects.toThrow(/already awaiting/);
    sink.handleResponse(response("c7", true));
    await expect(first).resolves.toMatchObject({ correlationId: "c7" });
  });

  it("publish is fire-and-forget — sends the DATA frame without awaiting a response", async () => {
    const publisher = new FakeSessionPublisher();
    const sink = makeSink(publisher);
    sink.publish(command("c5"));
    await vi.advanceTimersByTimeAsync(0);
    const sent = publisher.withDataKind(MatterBridgeDataKinds.CanonicalCommand);
    expect(sent).toHaveLength(1);
    const read = SessionProtocol.tryReadData<MatterBridgeCanonicalCommand>(
      sent[0]!,
      MatterBridgeDataKinds.CanonicalCommand,
    );
    expect(read.payload).not.toHaveProperty("answerWithinMs");
    expect(sink.inFlight).toBe(0);
  });

  it("a publish failure (queue full) fails the await immediately (never hangs to the timeout)", async () => {
    const publisher = new FakeSessionPublisher();
    publisher.accept = false;
    const sink = makeSink(publisher);
    await expect(sink.publishAndAwait(command("c8"), 3000)).rejects.toThrow();
    expect(sink.inFlight).toBe(0);
  });

  it("cancelAll rejects all in-flight awaits (graceful shutdown)", async () => {
    const publisher = new FakeSessionPublisher();
    const sink = makeSink(publisher);
    const pending = sink.publishAndAwait(command("c6"), 10_000);
    const assertion = expect(pending).rejects.toThrow(/shutting down/);
    sink.cancelAll();
    await assertion;
  });
});
