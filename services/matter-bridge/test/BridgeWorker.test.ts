import { describe, expect, it, vi } from "vitest";

import { BridgeWorker, type BridgeWorkerOptions } from "../src/bridge/BridgeWorker.js";
import { ExposureStore, InMemoryExposurePersistence } from "../src/bridge/ExposureStore.js";
import type { CommissioningController } from "../src/matter/CommissioningController.js";
import type { EndpointFactory } from "../src/matter/EndpointFactory.js";
import type { SessionCommandSink } from "../src/bridge/SessionCommandSink.js";
import type { StateFeed } from "../src/bridge/StateFeed.js";
import {
  MatterBridgeCommandKinds,
  MatterBridgeDataKinds,
} from "../src/session/frames.js";
import { SessionProtocol } from "@reeve-iot/workload-client";
import type {
  MatterBridgeCommissioningState,
  MatterBridgeExposeDevice,
  MatterBridgeExposeSnapshot,
  MatterBridgeFabricList,
  MatterBridgeStateMessage,
} from "../src/protocol/index.js";
import { FakeSessionPublisher } from "./sessionFakes.js";

type SnapshotPort = NonNullable<BridgeWorkerOptions["snapshotSource"]>;
type TicketPort = NonNullable<BridgeWorkerOptions["mediaTicketSource"]>;

const INSTANCE = "matter-bridge-1";
const A = "aaaaaaaa-0000-0000-0000-000000000001";
const B = "bbbbbbbb-0000-0000-0000-000000000002";

function device(id: string): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: id,
    friendlyName: "Lamp",
    deviceType: "Light",
    availability: "Online",
    availabilityDescriptor: {
      deviceType: "Light",
      capabilities: [{ key: "light.isOn", kind: "Toggle", controllable: true, label: "On", isCritical: false }],
    },
  };
}

function commandPayload(payload: unknown): string {
  return JSON.stringify(payload);
}

async function setup(extra: Partial<BridgeWorkerOptions> = {}) {
  const publisher = new FakeSessionPublisher();
  const store = new ExposureStore(new InMemoryExposurePersistence());
  await store.load();

  const exposeDevice = vi.fn(async (_device: MatterBridgeExposeDevice): Promise<unknown[]> => []);
  const unexposeDevice = vi.fn(async (_id: string, _preserveStorage?: boolean) => {});
  const factory = { exposeDevice, unexposeDevice, size: 0 } as unknown as EndpointFactory;

  const applyState = vi.fn(async () => ({ applied: true }));
  const applyFromSnapshot = vi.fn(async () => true);
  const forget = vi.fn();
  const noteRebuilt = vi.fn();
  const stateFeed = { apply: applyState, applyFromSnapshot, forget, noteRebuilt } as unknown as StateFeed;

  const handleResponse = vi.fn();
  const commandSink = { handleResponse } as unknown as SessionCommandSink;

  const openPairingWindow = vi.fn(async () => ({
    qrPairingCode: "MT:X",
    manualPairingCode: "1",
    expiresAt: new Date(),
  }));
  const removeFabric = vi.fn(async () => 0);
  const rotateCodes = vi.fn(async () => {});
  const currentFabricList = vi.fn((): MatterBridgeFabricList => ({ fabrics: [] }));
  const currentCommissioningState = vi.fn((): MatterBridgeCommissioningState => ({
    commissioned: false,
    windowOpen: false,
    vendorId: 0xfff1,
    productId: 0x8000,
  }));
  const commissioning = {
    openPairingWindow,
    removeFabric,
    rotateCodes,
    currentFabricList,
    currentCommissioningState,
  } as unknown as CommissioningController;

  const worker = new BridgeWorker({
    publisher,
    instanceId: INSTANCE,
    factory,
    store,
    stateFeed,
    commandSink,
    commissioning,
    ...extra,
  });
  return {
    publisher,
    worker,
    store,
    exposeDevice,
    unexposeDevice,
    applyState,
    applyFromSnapshot,
    noteRebuilt,
    forget,
    handleResponse,
    openPairingWindow,
    removeFabric,
    rotateCodes,
    currentFabricList,
    currentCommissioningState,
  };
}

describe("BridgeWorker — inbound COMMAND routing", () => {
  it("matterBridge.expose.snapshot builds endpoints and ignores a stale-revision replay", async () => {
    const { worker, exposeDevice } = await setup();
    const snap: MatterBridgeExposeSnapshot = { revision: 1, devices: [device(A)] };
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, commandPayload(snap));
    expect(exposeDevice).toHaveBeenCalledTimes(1);

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, commandPayload(snap));
    expect(exposeDevice).toHaveBeenCalledTimes(1);
  });

  it("matterBridge.expose.add (re)builds one device endpoint", async () => {
    const { worker, exposeDevice } = await setup();
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeAdd, commandPayload(device(A)));
    expect(exposeDevice).toHaveBeenCalledTimes(1);
  });

  it("matterBridge.expose.remove closes the device endpoints + forgets its state sequence", async () => {
    const { worker, store, unexposeDevice, forget } = await setup();
    await store.applyAdd(device(A));
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeRemove, commandPayload({ logicalDeviceId: A }));
    expect(unexposeDevice).toHaveBeenCalledWith(A);
    expect(forget).toHaveBeenCalledWith(A);
  });

  it("matterBridge.state routes to the StateFeed", async () => {
    const { worker, applyState } = await setup();
    const msg: MatterBridgeStateMessage = {
      logicalDeviceId: A,
      canonicalState: {},
      timestamp: new Date().toISOString(),
      sequenceNumber: 1,
    };
    await worker.handleInboundCommand(MatterBridgeCommandKinds.State, commandPayload(msg));
    expect(applyState).toHaveBeenCalledTimes(1);
  });

  it("matterBridge.commissioning.request {open-window|remove-fabric|rotate} routes to the controller", async () => {
    const { worker, openPairingWindow, removeFabric, rotateCodes } = await setup();
    await worker.handleInboundCommand(MatterBridgeCommandKinds.CommissioningRequest, commandPayload({ action: "open-window" }));
    await worker.handleInboundCommand(
      MatterBridgeCommandKinds.CommissioningRequest,
      commandPayload({ action: "remove-fabric", fabricIndex: 2 }),
    );
    await worker.handleInboundCommand(MatterBridgeCommandKinds.CommissioningRequest, commandPayload({ action: "rotate" }));
    expect(openPairingWindow).toHaveBeenCalled();
    expect(removeFabric).toHaveBeenCalledWith(2);
    expect(rotateCodes).toHaveBeenCalled();
  });

  it("an unknown/malformed inbound command is a no-op (never throws — a hostile peer can't crash it)", async () => {
    const { worker, exposeDevice } = await setup();
    await expect(worker.handleInboundCommand("matterBridge.unknown", "{}")).resolves.toBeUndefined();
    await expect(worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, "not json")).resolves.toBeUndefined();
    expect(exposeDevice).not.toHaveBeenCalled();
  });

  it("stopAccepting() makes inbound expose/state a no-op (graceful shutdown)", async () => {
    const { worker, exposeDevice } = await setup();
    worker.stopAccepting();
    await worker.handleInboundCommand(
      MatterBridgeCommandKinds.ExposeSnapshot,
      commandPayload({ revision: 1, devices: [device(A)] }),
    );
    expect(exposeDevice).not.toHaveBeenCalled();
  });
});

describe("BridgeWorker — overlapping exposure frames", () => {
  it("a snapshot that un-exposes a device still being built waits for the build and then removes it", async () => {
    const { worker, exposeDevice, unexposeDevice } = await setup();
    const live = new Set<string>();
    let releaseBuild: () => void = () => {};
    exposeDevice.mockImplementationOnce(async (d: MatterBridgeExposeDevice) => {
      await new Promise<void>((resolve) => {
        releaseBuild = resolve;
      });
      live.add(d.logicalDeviceId);
      return [];
    });
    unexposeDevice.mockImplementation(async (id: string) => {
      live.delete(id);
    });

    const first = worker.handleInboundCommand(
      MatterBridgeCommandKinds.ExposeSnapshot,
      commandPayload({ revision: 1, devices: [device(A)] } satisfies MatterBridgeExposeSnapshot),
    );
    await vi.waitFor(() => expect(exposeDevice).toHaveBeenCalledTimes(1));
    const second = worker.handleInboundCommand(
      MatterBridgeCommandKinds.ExposeSnapshot,
      commandPayload({ revision: 2, devices: [] } satisfies MatterBridgeExposeSnapshot),
    );
    await new Promise<void>((resolve) => setImmediate(resolve));
    releaseBuild();
    await Promise.all([first, second]);

    expect(live.has(A)).toBe(false);
  });

  it("an exposure frame whose work throws does not stall the frames behind it", async () => {
    const { worker, exposeDevice, unexposeDevice } = await setup();
    unexposeDevice.mockRejectedValueOnce(new Error("close failed"));
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeAdd, commandPayload(device(A)));
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeAdd, commandPayload(device(B)));
    expect(exposeDevice).toHaveBeenCalledTimes(1);
    expect(exposeDevice).toHaveBeenCalledWith(expect.objectContaining({ logicalDeviceId: B }));
  });

  it("an endpoint build that never finishes reports itself stuck and lets the frames behind it run", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    try {
      const error = vi.spyOn(console, "error").mockImplementation(() => undefined);
      const onEndpointBuildStuck = vi.fn();
      const { worker, store, exposeDevice } = await setup({ endpointBuildTimeoutMs: 1_000, onEndpointBuildStuck });
      exposeDevice.mockImplementationOnce(() => new Promise<unknown[]>(() => {}));

      const hung = worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeAdd, commandPayload(device(A)));
      const behind = worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeAdd, commandPayload(device(B)));
      await vi.waitFor(() => expect(exposeDevice).toHaveBeenCalledTimes(1));
      expect(onEndpointBuildStuck).not.toHaveBeenCalled();
      await vi.advanceTimersByTimeAsync(1_000);
      await Promise.all([hung, behind]);

      expect(onEndpointBuildStuck).toHaveBeenCalledWith(A);
      expect(store.devices.map((d) => d.logicalDeviceId)).not.toContain(A);
      expect(exposeDevice).toHaveBeenLastCalledWith(expect.objectContaining({ logicalDeviceId: B }));
      error.mockRestore();
    } finally {
      vi.useRealTimers();
    }
  });

  it("a stored device whose endpoint build never finishes at boot is forgotten and reported stuck", async () => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    try {
      const error = vi.spyOn(console, "error").mockImplementation(() => undefined);
      const onEndpointBuildStuck = vi.fn();
      const { worker, store, exposeDevice } = await setup({ endpointBuildTimeoutMs: 1_000, onEndpointBuildStuck });
      await store.applyAdd(device(A));
      await store.applyAdd(device(B));
      exposeDevice.mockImplementationOnce(() => new Promise<unknown[]>(() => {}));

      const boot = worker.rebuildFromStore();
      await vi.waitFor(() => expect(exposeDevice).toHaveBeenCalledTimes(1));
      await vi.advanceTimersByTimeAsync(1_000);
      await boot;

      expect(onEndpointBuildStuck).toHaveBeenCalledTimes(1);
      expect(store.devices.map((d) => d.logicalDeviceId)).toEqual([B]);
      expect(exposeDevice).toHaveBeenCalledTimes(2);
      error.mockRestore();
    } finally {
      vi.useRealTimers();
    }
  });

  it("a device whose endpoint build failed is built again by the next snapshot", async () => {
    const { worker, exposeDevice } = await setup();
    exposeDevice.mockRejectedValueOnce(new Error("aggregator.add failed"));
    await worker.handleInboundCommand(
      MatterBridgeCommandKinds.ExposeSnapshot,
      commandPayload({ revision: 1, devices: [device(A)] } satisfies MatterBridgeExposeSnapshot),
    );
    await worker.handleInboundCommand(
      MatterBridgeCommandKinds.ExposeSnapshot,
      commandPayload({ revision: 2, devices: [device(A)] } satisfies MatterBridgeExposeSnapshot),
    );
    expect(exposeDevice).toHaveBeenCalledTimes(2);
  });

  it("a device whose expose/add build failed is built again by the next snapshot", async () => {
    const { worker, exposeDevice } = await setup();
    exposeDevice.mockRejectedValueOnce(new Error("aggregator.add failed"));
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeAdd, commandPayload(device(A)));
    await worker.handleInboundCommand(
      MatterBridgeCommandKinds.ExposeSnapshot,
      commandPayload({ revision: 1, devices: [device(A)] } satisfies MatterBridgeExposeSnapshot),
    );
    expect(exposeDevice).toHaveBeenCalledTimes(2);
  });
});

describe("BridgeWorker — which removals erase an endpoint's identity", () => {
  const renamed = (id: string): MatterBridgeExposeDevice => ({ ...device(id), friendlyName: "Renamed lamp" });
  const snapshot = (revision: number, ...devices: MatterBridgeExposeDevice[]): string =>
    commandPayload({ revision, devices } satisfies MatterBridgeExposeSnapshot);
  const withRetained = (revision: number, retainedDeviceIds: string[], ...devices: MatterBridgeExposeDevice[]): string =>
    commandPayload({ revision, devices, retainedDeviceIds } satisfies MatterBridgeExposeSnapshot);

  it("a device a snapshot omits is deleted with its storage, and the others are left alone", async () => {
    const { worker, store, unexposeDevice, forget } = await setup();
    await store.applyAdd(device(A));
    await store.applyAdd(device(B));

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(1, device(A)));

    expect(unexposeDevice).toHaveBeenCalledWith(B, false);
    expect(unexposeDevice).not.toHaveBeenCalledWith(A, expect.anything());
    expect(unexposeDevice).toHaveBeenCalledTimes(1);
    expect(forget).toHaveBeenCalledWith(B);
  });

  it("a device the snapshot lists as retained is closed with its storage kept, and the others are still deleted", async () => {
    const { worker, store, unexposeDevice, forget } = await setup();
    await store.applyAdd(device(A));
    await store.applyAdd(device(B));

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, withRetained(1, [A]));

    expect(unexposeDevice).toHaveBeenCalledWith(A, true);
    expect(unexposeDevice).not.toHaveBeenCalledWith(A);
    expect(unexposeDevice).toHaveBeenCalledWith(B, false);
    expect(forget).toHaveBeenCalledWith(A);
    expect(forget).toHaveBeenCalledWith(B);
  });

  it("a disabled device that is enabled again is rebuilt, and one deleted afterwards is erased", async () => {
    const { worker, store, unexposeDevice, exposeDevice } = await setup();
    await store.applyAdd(device(A));

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, withRetained(1, [A]));
    expect(unexposeDevice).toHaveBeenLastCalledWith(A, true);

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(2, device(A)));
    expect(exposeDevice).toHaveBeenCalledTimes(1);

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(3));
    expect(unexposeDevice).toHaveBeenLastCalledWith(A, false);
  });

  it("an endpoint that will not close does not cost the rest of the snapshot", async () => {
    const error = vi.spyOn(console, "error").mockImplementation(() => undefined);
    try {
      const { worker, store, unexposeDevice, forget, currentFabricList } = await setup();
      await store.applyAdd(device(A));
      await store.applyAdd(device(B));
      unexposeDevice.mockImplementation(async (id: string) => {
        if (id === A) {
          throw new Error("close failed");
        }
      });

      await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(1));

      expect(unexposeDevice).toHaveBeenCalledWith(B, false);
      expect(forget).toHaveBeenCalledWith(A);
      expect(forget).toHaveBeenCalledWith(B);
      expect(currentFabricList).toHaveBeenCalled();
      expect(error).toHaveBeenCalledWith("[matter-bridge] bridge.unexpose_endpoint_failed", expect.objectContaining({ logicalDeviceId: A }));
    } finally {
      error.mockRestore();
    }
  });

  it("re-publishing an identical snapshot removes and rebuilds nothing", async () => {
    const { worker, unexposeDevice, exposeDevice } = await setup();
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(1, device(A), device(B)));
    exposeDevice.mockClear();
    unexposeDevice.mockClear();

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(2, device(A), device(B)));

    expect(unexposeDevice).not.toHaveBeenCalled();
    expect(exposeDevice).not.toHaveBeenCalled();
  });

  it("a snapshot that re-declares a device rebuilds it but keeps its persisted identity", async () => {
    const { worker, store, unexposeDevice, exposeDevice } = await setup();
    await store.applyAdd(device(A));

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(1, renamed(A)));

    expect(unexposeDevice).toHaveBeenCalledWith(A, true);
    expect(unexposeDevice).not.toHaveBeenCalledWith(A);
    expect(exposeDevice).toHaveBeenCalledTimes(1);
  });

  it("an expose/add that re-declares a device rebuilds it but keeps its persisted identity", async () => {
    const { worker, store, unexposeDevice, exposeDevice } = await setup();
    await store.applyAdd(device(A));

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeAdd, commandPayload(renamed(A)));

    expect(unexposeDevice).toHaveBeenCalledWith(A, true);
    expect(unexposeDevice).not.toHaveBeenCalledWith(A);
    expect(exposeDevice).toHaveBeenCalledTimes(1);
  });
});

describe("BridgeWorker — outbound DATA frames", () => {
  it("publishHealth / publishFabricList / publishFabricEvent / publishCommissioningState send DATA frames", async () => {
    const { worker, publisher } = await setup();
    await worker.publishHealth({
      adapterType: "matter-bridge",
      instanceId: INSTANCE,
      status: "Online",
      version: "1",
      capabilities: [],
    });
    await worker.publishFabricList({ fabrics: [] });
    await worker.publishFabricEvent({
      change: "added",
      fabric: { fabricIndex: 1, rootVendorId: 0x1349, nodeId: "1" },
      timestampUtc: new Date().toISOString(),
    });
    await worker.publishCommissioningState({
      commissioned: false,
      windowOpen: false,
      vendorId: 0xfff1,
      productId: 0x8000,
    });

    expect(publisher.sent.filter((e) => e.dataKind === "health")).toHaveLength(1);
    expect(publisher.withDataKind(MatterBridgeDataKinds.FabricList)).toHaveLength(1);
    expect(publisher.withDataKind(MatterBridgeDataKinds.FabricEvent)).toHaveLength(1);
    expect(publisher.withDataKind(MatterBridgeDataKinds.Commissioning)).toHaveLength(1);
  });

  it("commissioning/state carries the QR/pairing code payload verbatim on the DATA frame", async () => {
    const { worker, publisher } = await setup();
    await worker.publishCommissioningState({
      commissioned: false,
      windowOpen: true,
      vendorId: 0xfff1,
      productId: 0x8000,
      qrCodePayload: "MT:ABCDEF",
      manualPairingCode: "12345678901",
    });
    const sent = publisher.withDataKind(MatterBridgeDataKinds.Commissioning);
    const read = SessionProtocol.tryReadData<MatterBridgeCommissioningState>(sent[0]!, MatterBridgeDataKinds.Commissioning);
    expect(read.payload?.qrCodePayload).toBe("MT:ABCDEF");
    expect(read.payload?.manualPairingCode).toBe("12345678901");
  });
});

describe("BridgeWorker — reconnect snapshot re-emit (birth/resync)", () => {
  it("emitReconnectSnapshot re-emits fabric/list + commissioning/state as DATA frames", async () => {
    const { worker, publisher, currentFabricList, currentCommissioningState } = await setup();
    await worker.emitReconnectSnapshot();
    expect(currentFabricList).toHaveBeenCalled();
    expect(currentCommissioningState).toHaveBeenCalled();
    expect(publisher.withDataKind(MatterBridgeDataKinds.FabricList)).toHaveLength(1);
    expect(publisher.withDataKind(MatterBridgeDataKinds.Commissioning)).toHaveLength(1);
  });
});

describe("BridgeWorker — an expose/snapshot is the backend link's birth signal", () => {
  it("re-announces commissioning state + fabric list after applying a snapshot", async () => {
    const { worker, publisher, currentCommissioningState, currentFabricList } = await setup();

    await worker.handleInboundCommand(
      MatterBridgeCommandKinds.ExposeSnapshot,
      commandPayload({ revision: 1, devices: [device(A)] } satisfies MatterBridgeExposeSnapshot),
    );

    expect(currentCommissioningState).toHaveBeenCalled();
    expect(currentFabricList).toHaveBeenCalled();
    const kinds = publisher.sent.map((f) => f.dataKind);
    expect(kinds).toContain(MatterBridgeDataKinds.Commissioning);
    expect(kinds).toContain(MatterBridgeDataKinds.FabricList);
  });

  it("pushes a shape-unchanged snapshot's canonical state to the standing endpoints", async () => {
    const { worker, exposeDevice, applyFromSnapshot } = await setup();
    const payload = commandPayload({ revision: 1, devices: [device(A)] } satisfies MatterBridgeExposeSnapshot);

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, payload);
    expect(exposeDevice).toHaveBeenCalledTimes(1);
    expect(applyFromSnapshot).not.toHaveBeenCalled();

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, payload);
    expect(exposeDevice).toHaveBeenCalledTimes(1);
    expect(applyFromSnapshot).toHaveBeenCalledTimes(1);
  });

  it("orders a snapshot's state against live frames by the snapshot's link sequence", async () => {
    const { worker, applyFromSnapshot, noteRebuilt } = await setup();
    const payload = commandPayload({ revision: 1, sequenceNumber: 4242, devices: [device(A)] } satisfies MatterBridgeExposeSnapshot);

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, payload);
    expect((noteRebuilt.mock.calls[0] as unknown[])[1]).toBe(4242);
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, payload);

    expect((applyFromSnapshot.mock.calls[0] as unknown[])[1]).toBe(4242);
  });

  it("marks an exposed device that went Offline unreachable in place instead of rebuilding it", async () => {
    const { worker, exposeDevice, unexposeDevice, applyFromSnapshot } = await setup();
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, commandPayload({ revision: 1, devices: [device(A)] } satisfies MatterBridgeExposeSnapshot));
    const offline = { ...device(A), availability: "Offline", availabilityDescriptor: { deviceType: "Light" as const, capabilities: [] } };
    const unexposedBefore = unexposeDevice.mock.calls.length;

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, commandPayload({ revision: 2, sequenceNumber: 77, devices: [offline] } satisfies MatterBridgeExposeSnapshot));

    expect(exposeDevice).toHaveBeenCalledTimes(1);
    expect(unexposeDevice.mock.calls).toHaveLength(unexposedBefore);
    expect((applyFromSnapshot.mock.calls[0] as unknown[])[1]).toBe(77);
  });

  it("a failed state projection does not cost the snapshot its re-announce", async () => {
    const { worker, publisher, applyFromSnapshot } = await setup();
    const payload = commandPayload({ revision: 1, devices: [device(A)] } satisfies MatterBridgeExposeSnapshot);
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, payload);
    const afterFirst = publisher.sent.length;
    applyFromSnapshot.mockRejectedValueOnce(new Error("projection blew up"));

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, payload);

    const kinds = publisher.sent.slice(afterFirst).map((f) => f.dataKind);
    expect(kinds).toContain(MatterBridgeDataKinds.Commissioning);
  });

  it("re-announces even when the snapshot changes nothing (a re-entered link still needs the state)", async () => {
    const { worker, publisher } = await setup();
    const payload = commandPayload({ revision: 1, devices: [device(A)] } satisfies MatterBridgeExposeSnapshot);

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, payload);
    const afterFirst = publisher.sent.length;

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, payload);

    expect(publisher.sent.length).toBeGreaterThan(afterFirst);
    const kinds = publisher.sent.slice(afterFirst).map((f) => f.dataKind);
    expect(kinds).toContain(MatterBridgeDataKinds.Commissioning);
  });

  it("applies a snapshot whose revision repeats and exposes its devices", async () => {
    const { worker, exposeDevice } = await setup();

    await worker.handleInboundCommand(
      MatterBridgeCommandKinds.ExposeSnapshot,
      commandPayload({ revision: 1, devices: [device(A)] } satisfies MatterBridgeExposeSnapshot),
    );
    exposeDevice.mockClear();

    await worker.handleInboundCommand(
      MatterBridgeCommandKinds.ExposeSnapshot,
      commandPayload({ revision: 1, devices: [device(A), device(B)] } satisfies MatterBridgeExposeSnapshot),
    );

    expect(exposeDevice).toHaveBeenCalled();
  });

  it("one device whose endpoint build throws costs neither the rest of the snapshot nor the re-announce", async () => {
    const { worker, publisher, exposeDevice } = await setup();
    exposeDevice.mockImplementationOnce(async () => {
      throw new Error("Behaviors have errors");
    });

    await worker.handleInboundCommand(
      MatterBridgeCommandKinds.ExposeSnapshot,
      commandPayload({ revision: 1, devices: [device(A), device(B)] } satisfies MatterBridgeExposeSnapshot),
    );

    expect(exposeDevice).toHaveBeenCalledTimes(2);
    expect(publisher.sent.map((f) => f.dataKind)).toContain(MatterBridgeDataKinds.Commissioning);
  });

  it("rebuildFromStore survives a persisted device that cannot construct", async () => {
    const { worker, store, exposeDevice } = await setup();
    await store.applySnapshot({ revision: 1, devices: [device(A), device(B)] });
    exposeDevice.mockClear();
    exposeDevice.mockImplementationOnce(async () => {
      throw new Error("Behaviors have errors");
    });

    await expect(worker.rebuildFromStore()).resolves.toBeUndefined();
    expect(exposeDevice).toHaveBeenCalledTimes(2);
  });
});

describe("BridgeWorker — reply routing", () => {
  it("routes a media-ticket answer to the ticket source and nowhere else", async () => {
    const handleTicket = vi.fn();
    const handleSnapshot = vi.fn();
    const { worker } = await setup({
      mediaTicketSource: { handleResponse: handleTicket } as unknown as TicketPort,
      snapshotSource: { handleResponse: handleSnapshot } as unknown as SnapshotPort,
    });

    await worker.handleInboundCommand(
      MatterBridgeCommandKinds.MediaTicketResponse,
      commandPayload({ correlationId: "c1", success: true, ticket: "t", streamPath: "/media/x" }),
    );

    expect(handleTicket).toHaveBeenCalledTimes(1);
    expect(handleTicket.mock.calls[0]?.[0]).toMatchObject({ correlationId: "c1", ticket: "t" });
    expect(handleSnapshot).not.toHaveBeenCalled();
  });

  it("routes a snapshot answer to the snapshot source and nowhere else", async () => {
    const handleTicket = vi.fn();
    const handleSnapshot = vi.fn();
    const { worker } = await setup({
      mediaTicketSource: { handleResponse: handleTicket } as unknown as TicketPort,
      snapshotSource: { handleResponse: handleSnapshot } as unknown as SnapshotPort,
    });

    await worker.handleInboundCommand(
      MatterBridgeCommandKinds.SnapshotResponse,
      commandPayload({ correlationId: "c2", success: true, dataBase64: "AA==" }),
    );

    expect(handleSnapshot).toHaveBeenCalledTimes(1);
    expect(handleTicket).not.toHaveBeenCalled();
  });

  it("still settles a ticket already in flight once the bridge has stopped accepting work", async () => {
    const handleTicket = vi.fn();
    const { worker } = await setup({
      mediaTicketSource: { handleResponse: handleTicket } as unknown as TicketPort,
    });
    worker.stopAccepting();

    await worker.handleInboundCommand(
      MatterBridgeCommandKinds.MediaTicketResponse,
      commandPayload({ correlationId: "c3", success: false, errorCode: "NotVisible" }),
    );

    expect(handleTicket).toHaveBeenCalledTimes(1);
  });

  it("survives a media-ticket answer that is not JSON at all", async () => {
    const handleTicket = vi.fn();
    const { worker } = await setup({
      mediaTicketSource: { handleResponse: handleTicket } as unknown as TicketPort,
    });

    await expect(
      worker.handleInboundCommand(MatterBridgeCommandKinds.MediaTicketResponse, "{not json"),
    ).resolves.toBeUndefined();
    expect(handleTicket).not.toHaveBeenCalled();
  });

  it("does not fall over when a ticket answer arrives with no media plane wired", async () => {
    const { worker } = await setup();

    await expect(
      worker.handleInboundCommand(
        MatterBridgeCommandKinds.MediaTicketResponse,
        commandPayload({ correlationId: "c4", success: true, ticket: "t", streamPath: "/media/x" }),
      ),
    ).resolves.toBeUndefined();
  });
});

describe("BridgeWorker — a changed area label re-declares the endpoint", () => {
  const withLabels = (areaLabels?: Record<string, string>, offered: string[] = ["Kuchnia", "Salon"]): MatterBridgeExposeDevice => ({
    ...device(A),
    deviceType: "Vacuum",
    availabilityDescriptor: {
      deviceType: "Vacuum",
      capabilities: [{ key: "vacuum.selectedAreas", kind: "TokenSet", controllable: true, label: "Areas", isCritical: false, allowedTokens: offered }],
    },
    ...(areaLabels ? { areaLabels } : {}),
  });
  const snapshot = (revision: number, d: MatterBridgeExposeDevice): string =>
    commandPayload({ revision, devices: [d] } satisfies MatterBridgeExposeSnapshot);

  it("a new, a changed and a cleared label each rebuild the endpoint with the storage kept, and an unchanged one does not", async () => {
    const { worker, exposeDevice, unexposeDevice } = await setup();
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(1, withLabels()));
    expect(exposeDevice).toHaveBeenCalledTimes(1);

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(2, withLabels({ Kuchnia: "Kitchen" })));
    expect(exposeDevice).toHaveBeenCalledTimes(2);
    expect(exposeDevice).toHaveBeenLastCalledWith(expect.objectContaining({ areaLabels: { Kuchnia: "Kitchen" } }));
    expect(unexposeDevice).toHaveBeenLastCalledWith(A, true);

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(3, withLabels({ Kuchnia: "Kitchen" })));
    expect(exposeDevice).toHaveBeenCalledTimes(2);

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(4, withLabels({ Kuchnia: "Cooking room" })));
    expect(exposeDevice).toHaveBeenCalledTimes(3);

    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(5, withLabels()));
    expect(exposeDevice).toHaveBeenCalledTimes(4);
    expect(exposeDevice).toHaveBeenLastCalledWith(expect.not.objectContaining({ areaLabels: expect.anything() }));
  });

  it("a label for an area the device does not offer is not a change, whether written, changed or cleared", async () => {
    const { worker, exposeDevice } = await setup();
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(1, withLabels({ Kuchnia: "Kitchen" })));
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(2, withLabels({ Kuchnia: "Kitchen", Gone: "Old room" })));
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(3, withLabels({ Kuchnia: "Kitchen", Gone: "Renamed" })));
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(4, withLabels({ Kuchnia: "Kitchen" })));
    expect(exposeDevice).toHaveBeenCalledTimes(1);
  });

  it("a label becomes a change once its area is offered", async () => {
    const { worker, exposeDevice } = await setup();
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(1, withLabels({ Garage: "Workshop" }, ["Kuchnia"])));
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(2, withLabels({ Garage: "Workshop" }, ["Kuchnia", "Garage"])));
    expect(exposeDevice).toHaveBeenCalledTimes(2);
  });

  it("the same labels in another key order are not a change", async () => {
    const { worker, exposeDevice } = await setup();
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(1, withLabels({ Kuchnia: "Kitchen", Salon: "Lounge" })));
    await worker.handleInboundCommand(MatterBridgeCommandKinds.ExposeSnapshot, snapshot(2, withLabels({ Salon: "Lounge", Kuchnia: "Kitchen" })));
    expect(exposeDevice).toHaveBeenCalledTimes(1);
  });
});
