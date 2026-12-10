import { describe, expect, it, vi } from "vitest";

import { SessionBridgeClient } from "../src/session/SessionBridgeClient.js";
import { MatterBridgeCommandKinds, MatterBridgeDataKinds } from "../src/session/frames.js";
import {
  SessionProtocol,
  type AdapterCommand,
  type AdapterCommandResponse,
  type WorkloadClientTransport,
  type WorkloadSessionClientOptions,
} from "@reeve-iot/workload-client";
import type { MatterBridgeCommandResponse } from "../src/protocol/index.js";

class StubClient {
  readonly options: WorkloadSessionClientOptions;
  started = false;
  constructor(options: WorkloadSessionClientOptions) {
    this.options = options;
  }
  start(): void {
    this.started = true;
  }
  async stop(): Promise<void> {
    this.started = false;
  }
}

class FakeTransport implements WorkloadClientTransport {
  readonly sent: Uint8Array[] = [];
  connected = false;
  async connect(): Promise<void> {
    this.connected = true;
  }
  async send(utf8Frame: Uint8Array): Promise<void> {
    this.sent.push(utf8Frame);
  }
  async receive(): Promise<Uint8Array | null> {
    return null;
  }
  async close(): Promise<void> {}
  async dispose(): Promise<void> {
    this.connected = false;
  }
}

function build(overrides: Partial<Parameters<typeof makeClient>[0]> = {}) {
  return makeClient(overrides);
}

function makeClient(opts: {
  onInboundCommand?: (kind: string, payloadJson: string | undefined) => void;
  onCommandResponse?: (r: AdapterCommandResponse) => void;
  onReconnected?: () => void;
  innerTransport?: FakeTransport;
}) {
  let stub!: StubClient;
  const client = new SessionBridgeClient({
    gatewayUrl: "wss://gw.example/ws/workloads/matter-bridge-1",
    token: "rwt_test",
    instanceId: "matter-bridge-1",
    appVersion: "1.0.0",
    specHash: "spec-hash",
    onInboundCommand: opts.onInboundCommand ?? (() => {}),
    onCommandResponse: opts.onCommandResponse ?? (() => {}),
    ...(opts.onReconnected ? { observer: { onReconnected: opts.onReconnected } } : {}),
    ...(opts.innerTransport ? { buildInnerTransport: () => opts.innerTransport! } : {}),
    buildClient: (o) => {
      stub = new StubClient(o) as unknown as never;
      return stub as unknown as never;
    },
  });
  return { client, stub: () => stub };
}

describe("SessionBridgeClient — inbound COMMAND routing", () => {
  it("routes a backend→bridge control COMMAND to onInboundCommand", () => {
    const onInboundCommand = vi.fn();
    const { stub } = build({ onInboundCommand });
    const command: AdapterCommand = {
      commandKind: MatterBridgeCommandKinds.ExposeAdd,
      correlationId: "c1",
      payloadJson: JSON.stringify({ logicalDeviceId: "d1" }),
    };
    const response = stub().options.owner.handleCommand(command, new AbortController().signal);
    expect(onInboundCommand).toHaveBeenCalledWith(MatterBridgeCommandKinds.ExposeAdd, command.payloadJson);
    expect((response as AdapterCommandResponse).correlationId).toBe("c1");
    expect((response as AdapterCommandResponse).success).toBe(true);
  });

  it("returns each command response immediately while inbound work is still running", async () => {
    let finish!: () => void;
    const applied: number[] = [];
    let pending = false;
    let latest = 0;
    const { stub } = build({ onInboundCommand: (_kind, payload) => {
      latest = Number(payload);
      if (pending) return Promise.resolve();
      pending = true;
      applied.push(latest);
      return new Promise<void>((resolve) => { finish = () => { applied.push(latest); resolve(); }; });
    } });
    const owner = stub().options.owner;
    const first = Array.from({ length: 100 }, (_, i) => owner.handleCommand({ commandKind: MatterBridgeCommandKinds.State, correlationId: `state-${i}`, payloadJson: String(i) }, new AbortController().signal));
    const command = owner.handleCommand({ commandKind: MatterBridgeCommandKinds.ExposeAdd, correlationId: "command", payloadJson: "{}" }, new AbortController().signal);
    expect((first[0] as AdapterCommandResponse).correlationId).toBe("state-0");
    expect((command as AdapterCommandResponse).correlationId).toBe("command");
    finish();
    expect(applied.length).toBeLessThanOrEqual(2);
  });

  it("routes a matterBridge.command.response COMMAND to onCommandResponse (NOT to onInboundCommand)", () => {
    const onInboundCommand = vi.fn();
    const onCommandResponse = vi.fn();
    const { stub } = build({ onInboundCommand, onCommandResponse });
    const reply: MatterBridgeCommandResponse = { correlationId: "c2", success: true, status: "Accepted" };
    const command: AdapterCommand = {
      commandKind: MatterBridgeCommandKinds.CommandResponse,
      correlationId: "c2",
      payloadJson: JSON.stringify(reply),
    };
    stub().options.owner.handleCommand(command, new AbortController().signal);
    expect(onCommandResponse).toHaveBeenCalledWith(expect.objectContaining({ correlationId: "c2", success: true }));
    expect(onInboundCommand).not.toHaveBeenCalled();
  });

  it("routes a matterBridge.scene.response COMMAND to onCommandResponse", () => {
    const onCommandResponse = vi.fn();
    const { stub } = build({ onCommandResponse });
    const reply: MatterBridgeCommandResponse = { correlationId: "s1", success: true };
    stub().options.owner.handleCommand(
      { commandKind: MatterBridgeCommandKinds.SceneResponse, correlationId: "s1", payloadJson: JSON.stringify(reply) },
      new AbortController().signal,
    );
    expect(onCommandResponse).toHaveBeenCalledWith(expect.objectContaining({ correlationId: "s1" }));
  });

  it("a malformed *.response payload is dropped (never throws; no onCommandResponse call)", () => {
    const onCommandResponse = vi.fn();
    const { stub } = build({ onCommandResponse });
    expect(() =>
      stub().options.owner.handleCommand(
        { commandKind: MatterBridgeCommandKinds.CommandResponse, correlationId: "x", payloadJson: "not json" },
        new AbortController().signal,
      ),
    ).not.toThrow();
    expect(onCommandResponse).not.toHaveBeenCalled();
  });

  it("buildSnapshot returns an EMPTY generic snapshot (the bridge owns no generic devices/states)", () => {
    const { stub } = build({});
    const snap = stub().options.owner.buildSnapshot(new AbortController().signal);
    expect(snap).toEqual({ devices: [], states: [] });
  });
});

describe("SessionBridgeClient — outbound DATA via the captured transport", () => {
  it("drops publishData with no live transport, then accepts + writes it once connected, drops after dispose", async () => {
    const inner = new FakeTransport();
    const { client, stub } = build({ innerTransport: inner });
    const envelope = SessionProtocol.createData({ correlationId: "c9" }, MatterBridgeDataKinds.CanonicalCommand);

    expect(client.publishData(envelope)).toBe(false);

    const wrapped = stub().options.transportFactory!.create();
    await wrapped.connect(new AbortController().signal);

    expect(client.publishData(envelope)).toBe(true);
    await vi.waitFor(() => expect(inner.sent).toHaveLength(1));
    const roundTripped = SessionProtocol.parseBytes(inner.sent[0]!).envelope!;
    expect(roundTripped.dataKind).toBe(MatterBridgeDataKinds.CanonicalCommand);

    await wrapped.dispose();
    expect(client.publishData(envelope)).toBe(false);
  });
});

describe("SessionBridgeClient — reconnect resync hook", () => {
  it("fires onReconnected when the client reports its snapshot was sent", async () => {
    const onReconnected = vi.fn();
    const { stub } = build({ onReconnected });
    stub().options.observer!.onSnapshotSent!({ devices: [], states: [] });
    await vi.waitFor(() => expect(onReconnected).toHaveBeenCalled());
  });

  it("start()/stop() delegate to the underlying client", async () => {
    const { client, stub } = build({});
    client.start();
    expect(stub().started).toBe(true);
    await client.stop();
    expect(stub().started).toBe(false);
  });
});
