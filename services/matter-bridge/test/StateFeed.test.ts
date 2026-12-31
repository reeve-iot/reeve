import { describe, expect, it, vi } from "vitest";

import { StateFeed } from "../src/bridge/StateFeed.js";
import type { EndpointFactory } from "../src/matter/EndpointFactory.js";
import type { DeviceMapper, DeviceMapperRegistry } from "../src/matter/DeviceMapper.js";
import { channelRef, singleRef, type MemberRef } from "../src/matter/identifiers.js";
import type {
  CapabilityAvailabilityDescriptor,
  MatterBridgeExposeDevice,
  MatterBridgeStateMessage,
} from "../src/protocol/index.js";

const DEVICE = "aaaaaaaa-0000-0000-0000-000000000001";

const descriptor: CapabilityAvailabilityDescriptor = {
  deviceType: "Light",
  capabilities: [{ key: "light.isOn", kind: "Toggle", controllable: true, label: "On", isCritical: false }],
};

function stateMessage(sequenceNumber: number, availability?: string): MatterBridgeStateMessage {
  return {
    logicalDeviceId: DEVICE,
    canonicalState: { "light.isOn": { kind: "Toggle", toggle: true } },
    timestamp: new Date().toISOString(),
    sequenceNumber,
    ...(availability !== undefined ? { availability } : {}),
  };
}

class TranslatorStub {
  readonly applied: unknown[] = [];
  async applyProjection(_endpoint: unknown, projection: unknown): Promise<void> {
    this.applied.push(projection);
  }
}

function makeFeed(): {
  feed: StateFeed;
  translator: TranslatorStub;
  setReachable: ReturnType<typeof vi.fn>;
  member: MemberRef;
} {
  const translator = new TranslatorStub();
  const member = singleRef(DEVICE);
  const setReachable = vi.fn(async () => {});
  const factory = {
    membersForDevice: (id: string) =>
      id === DEVICE ? [{ endpoint: {}, member, translator }] : [],
    setReachable,
  } as unknown as EndpointFactory;

  const mapper: DeviceMapper = {
    deviceType: "Light",
    matterEndpoints: () => [],
    stateToAttributes: (_member, state) => ({ set: { onOff: { onOff: true } }, applied: [], canonicalState: state } as never),
    wireCommands: () => {},
  };
  const registry = {
    forType: (t: string) => (t === "Light" ? mapper : undefined),
  } as unknown as DeviceMapperRegistry;

  const feed = new StateFeed({
    factory,
    registry,
    resolveDescriptor: (id) => (id === DEVICE ? descriptor : undefined),
  });
  return { feed, translator, setReachable, member };
}

function blockedFirstProjection(): { feed: StateFeed; release: () => void; projections: number; reachable: string[]; silent: (boolean | undefined)[]; projected: unknown[] } {
  const state = { projections: 0, reachable: [] as string[], silent: [] as (boolean | undefined)[], projected: [] as unknown[], release: () => {} };
  const translator = { async applyProjection() { state.projections++; if (state.projections === 1) await new Promise<void>((resolve) => { state.release = resolve; }); } };
  const mapper: DeviceMapper = { deviceType: "Light", matterEndpoints: () => [], stateToAttributes: (_member, canonical) => { state.projected.push(canonical); return { set: {}, applied: [] }; }, wireCommands: () => {} };
  const feed = new StateFeed({
    factory: { membersForDevice: () => [{ endpoint: {}, member: singleRef(DEVICE), translator }], setReachable: async (_id: string, a: string, silent?: boolean) => { state.reachable.push(a); state.silent.push(silent); } } as unknown as EndpointFactory,
    registry: { forType: () => mapper } as unknown as DeviceMapperRegistry,
    resolveDescriptor: () => descriptor,
  });
  return {
    feed,
    release: () => state.release(),
    get projections() { return state.projections; },
    reachable: state.reachable,
    silent: state.silent,
    projected: state.projected,
  };
}

describe("StateFeed — snapshot state reconciliation", () => {
  function exposeDevice(isOn: boolean, availability = "Online"): MatterBridgeExposeDevice {
    return {
      logicalDeviceId: DEVICE,
      friendlyName: "Lamp",
      deviceType: "Light",
      availability,
      availabilityDescriptor: descriptor,
      canonicalState: { "light.isOn": { kind: "Toggle", toggle: isOn } },
    };
  }

  it("applies a snapshot's canonical state to an already-exposed device", async () => {
    const { feed, translator } = makeFeed();

    const applied = await feed.applyFromSnapshot(exposeDevice(false));

    expect(applied).toBe(true);
    expect(translator.applied).toHaveLength(1);
  });

  it("does NOT clobber a device that has already had a live state frame", async () => {
    const { feed, translator } = makeFeed();
    await feed.apply(stateMessage(7));
    expect(translator.applied).toHaveLength(1);

    const applied = await feed.applyFromSnapshot(exposeDevice(false));

    expect(applied).toBe(false);
    expect(translator.applied).toHaveLength(1);
  });

  it("does not project a snapshot while a live apply is in flight", async () => {
    let release!: () => void;
    let projectionCount = 0;
    const translator = { async applyProjection() { projectionCount++; if (projectionCount === 1) await new Promise<void>((resolve) => { release = resolve; }); } };
    const mapper: DeviceMapper = { deviceType: "Light", matterEndpoints: () => [], stateToAttributes: () => ({ set: {}, applied: [] }), wireCommands: () => {} };
    const feed = new StateFeed({ factory: { membersForDevice: () => [{ endpoint: {}, member: singleRef(DEVICE), translator }], setReachable: async () => {} } as unknown as EndpointFactory, registry: { forType: () => mapper } as unknown as DeviceMapperRegistry, resolveDescriptor: () => descriptor });
    const applying = feed.apply(stateMessage(1));
    await Promise.resolve();
    expect(await feed.applyFromSnapshot(exposeDevice(false))).toBe(false);
    release();
    await applying;
  });

  it("is a no-op for a device the snapshot carries no state for", async () => {
    const { feed, translator } = makeFeed();
    const { canonicalState: _drop, ...noState } = exposeDevice(false);

    expect(await feed.applyFromSnapshot(noState)).toBe(false);
    expect(translator.applied).toHaveLength(0);
  });

  describe("with a link sequence", () => {
    it("does not let an OLDER snapshot undo a live frame that landed after it was built", async () => {
      const { feed, translator, setReachable } = makeFeed();
      await feed.apply(stateMessage(10, "Online"));
      setReachable.mockClear();

      const applied = await feed.applyFromSnapshot(exposeDevice(false, "Offline"), 5);

      expect(applied).toBe(false);
      expect(translator.applied).toHaveLength(1);
      expect(setReachable).not.toHaveBeenCalled();
    });

    it("does not re-apply a snapshot carrying the sequence already recorded", async () => {
      const { feed, translator } = makeFeed();
      await feed.apply(stateMessage(10));

      expect(await feed.applyFromSnapshot(exposeDevice(false), 10)).toBe(false);
      expect(translator.applied).toHaveLength(1);
    });

    it("lets a NEWER snapshot update state and reachability of a device that already had frames", async () => {
      const { feed, translator, setReachable } = makeFeed();
      await feed.apply(stateMessage(5, "Online"));

      const applied = await feed.applyFromSnapshot(exposeDevice(false, "Offline"), 9);

      expect(applied).toBe(true);
      expect(translator.applied).toHaveLength(2);
      expect(setReachable).toHaveBeenLastCalledWith(DEVICE, "Offline", undefined);
    });

    it("marks a device unreachable from a snapshot that carries no canonical state", async () => {
      const { feed, translator, setReachable } = makeFeed();
      await feed.apply(stateMessage(5, "Online"));
      const { canonicalState: _drop, ...noState } = exposeDevice(false, "Offline");

      await feed.applyFromSnapshot(noState, 9);

      expect(setReachable).toHaveBeenLastCalledWith(DEVICE, "Offline", undefined);
      expect(translator.applied).toHaveLength(1);
    });

    it("drops a live frame older than a snapshot already applied", async () => {
      const { feed, translator } = makeFeed();
      await feed.applyFromSnapshot(exposeDevice(false), 9);
      expect(translator.applied).toHaveLength(1);

      const result = await feed.apply(stateMessage(8));

      expect(result.applied).toBe(false);
      expect(translator.applied).toHaveLength(1);
    });

    it("applies a newer snapshot after the live apply that was in flight when it arrived", async () => {
      let release!: () => void;
      const reachable: string[] = [];
      let count = 0;
      const translator = { async applyProjection() { count++; if (count === 1) await new Promise<void>((resolve) => { release = resolve; }); } };
      const mapper: DeviceMapper = { deviceType: "Light", matterEndpoints: () => [], stateToAttributes: () => ({ set: {}, applied: [] }), wireCommands: () => {} };
      const feed = new StateFeed({ factory: { membersForDevice: () => [{ endpoint: {}, member: singleRef(DEVICE), translator }], setReachable: async (_id: string, a: string) => { reachable.push(a); } } as unknown as EndpointFactory, registry: { forType: () => mapper } as unknown as DeviceMapperRegistry, resolveDescriptor: () => descriptor });
      const live = feed.apply(stateMessage(1, "Online"));
      await Promise.resolve();
      const snapshot = feed.applyFromSnapshot(exposeDevice(false, "Offline"), 2);
      release();
      await live;

      expect(await snapshot).toBe(true);
      expect(reachable).toEqual(["Online", "Offline"]);
    });

    it("re-projects a newer snapshot's state even when it equals the last frame, correcting drift the feed never saw", async () => {
      const { feed, translator } = makeFeed();
      await feed.apply(stateMessage(5));

      await feed.applyFromSnapshot(exposeDevice(true), 9);

      expect(translator.applied).toHaveLength(2);
    });

    it("keeps a queued frame's state when a snapshot without state supersedes it", async () => {
      const gate = blockedFirstProjection();
      const first = gate.feed.apply(stateMessage(1, "Online"));
      await Promise.resolve();
      const queuedFrame = gate.feed.apply(stateMessage(2));
      const { canonicalState: _drop, ...noState } = exposeDevice(false, "Offline");
      const snapshot = gate.feed.applyFromSnapshot(noState, 3);
      gate.release();
      await Promise.all([first, queuedFrame, snapshot]);

      expect(gate.projected).toEqual([stateMessage(1).canonicalState, stateMessage(2).canonicalState]);
      expect(gate.reachable).toEqual(["Online", "Offline"]);
    });

    it("lets a later snapshot with state supersede a queued frame's availability, not lose it", async () => {
      const gate = blockedFirstProjection();
      const first = gate.feed.apply(stateMessage(1, "Online"));
      await Promise.resolve();
      const queuedFrame = gate.feed.apply(stateMessage(2, "Offline"));
      const snapshot = gate.feed.applyFromSnapshot(exposeDevice(false, ""), 3);
      gate.release();
      await Promise.all([first, queuedFrame, snapshot]);

      expect(gate.reachable).toEqual(["Online", ""]);
    });

    it("keeps a queued snapshot's silence when a newer frame carries no availability", async () => {
      const gate = blockedFirstProjection();
      const first = gate.feed.apply(stateMessage(1, "Online"));
      await Promise.resolve();
      const snapshot = gate.feed.applyFromSnapshot({ ...exposeDevice(false), silent: true }, 2);
      const button = gate.feed.apply(stateMessage(3));
      gate.release();
      await Promise.all([first, snapshot, button]);

      expect(gate.silent).toEqual([undefined, true]);
    });

    it("lets a queued report replace a queued snapshot's silence together with its availability", async () => {
      const gate = blockedFirstProjection();
      const first = gate.feed.apply(stateMessage(1, "Online"));
      await Promise.resolve();
      const snapshot = gate.feed.applyFromSnapshot({ ...exposeDevice(false), silent: true }, 2);
      const report = gate.feed.apply(stateMessage(3, "Online"));
      gate.release();
      await Promise.all([first, snapshot, report]);

      expect(gate.reachable).toEqual(["Online", "Online"]);
      expect(gate.silent).toEqual([undefined, undefined]);
    });

    it("records a rebuild so an older frame cannot apply over the freshly built endpoint", async () => {
      const { feed, translator } = makeFeed();
      feed.noteRebuilt(exposeDevice(true), 9);

      expect((await feed.apply(stateMessage(8))).droppedReason).toBe("stale-sequence");
      expect(translator.applied).toHaveLength(0);
    });

    it("drops a frame that was queued before a rebuild recorded a newer sequence", async () => {
      const gate = blockedFirstProjection();
      const first = gate.feed.apply(stateMessage(1));
      await Promise.resolve();
      const queued = gate.feed.apply(stateMessage(2));
      gate.feed.noteRebuilt(exposeDevice(true), 9);
      gate.release();
      await first;

      expect((await queued).droppedReason).toBe("stale-sequence");
      expect(gate.projections).toBe(1);
    });

    it("keeps an earlier pending availability when a newer frame carries none", async () => {
      let release!: () => void;
      const reachable: string[] = [];
      let count = 0;
      const translator = { async applyProjection() { count++; if (count === 1) await new Promise<void>((resolve) => { release = resolve; }); } };
      const mapper: DeviceMapper = { deviceType: "Light", matterEndpoints: () => [], stateToAttributes: () => ({ set: {}, applied: [] }), wireCommands: () => {} };
      const feed = new StateFeed({ factory: { membersForDevice: () => [{ endpoint: {}, member: singleRef(DEVICE), translator }], setReachable: async (_id: string, a: string) => { reachable.push(a); } } as unknown as EndpointFactory, registry: { forType: () => mapper } as unknown as DeviceMapperRegistry, resolveDescriptor: () => descriptor });
      const first = feed.apply(stateMessage(1, "Online"));
      await Promise.resolve();
      const snapshot = feed.applyFromSnapshot(exposeDevice(false, "Offline"), 2);
      const button = feed.apply(stateMessage(3));
      release();
      await Promise.all([first, snapshot, button]);

      expect(reachable).toEqual(["Online", "Offline"]);
    });
  });
});

describe("StateFeed — sequenceNumber ordering", () => {
  it("settles a failed apply and keeps draining both device queues", async () => {
    const failingFactory = { membersForDevice: () => [{ endpoint: {}, member: singleRef(DEVICE), translator: new TranslatorStub() }], setReachable: vi.fn(async (id: string) => { if (id === DEVICE) throw new Error("endpoint closed"); }) } as unknown as EndpointFactory;
    const errors = vi.spyOn(console, "error").mockImplementation(() => undefined);
    const mapper: DeviceMapper = { deviceType: "Light", matterEndpoints: () => [], stateToAttributes: () => ({ set: {}, applied: [] }), wireCommands: () => {} };
    const feed = new StateFeed({ factory: failingFactory, registry: { forType: () => mapper } as unknown as DeviceMapperRegistry, resolveDescriptor: () => descriptor });
    try {
      expect((await feed.apply(stateMessage(1, "Offline"))).droppedReason).toBe("apply-failed");
      expect((await feed.apply({ ...stateMessage(2), logicalDeviceId: "other" })).applied).toBe(true);
      expect((await feed.apply(stateMessage(3))).applied).toBe(true);
      expect(errors).toHaveBeenCalledWith(expect.stringContaining("bridge.state_apply_failed"), expect.objectContaining({ logicalDeviceId: DEVICE, error: expect.any(Error) }));
    } finally { errors.mockRestore(); }
  });

  it("stop settles pending frames and waits for the active frame", async () => {
    let release!: () => void;
    let count = 0;
    const translator = { async applyProjection() { count++; if (count === 1) await new Promise<void>((resolve) => { release = resolve; }); } };
    const mapper: DeviceMapper = { deviceType: "Light", matterEndpoints: () => [], stateToAttributes: () => ({ set: {}, applied: [] }), wireCommands: () => {} };
    const feed = new StateFeed({ factory: { membersForDevice: () => [{ endpoint: {}, member: singleRef(DEVICE), translator }], setReachable: async () => {} } as unknown as EndpointFactory, registry: { forType: () => mapper } as unknown as DeviceMapperRegistry, resolveDescriptor: () => descriptor });
    const first = feed.apply(stateMessage(1));
    const pending = feed.apply(stateMessage(2));
    const stopped = feed.stop();
    release();
    await stopped;
    expect((await first).applied).toBe(true);
    expect((await pending).droppedReason).toBe("stopped");
    expect(count).toBe(1);
  });
  it("coalesces a burst for one device while the single worker is busy", async () => {
    let release!: () => void;
    let blocked = false;
    let active = 0;
    let maxActive = 0;
    const applied: number[] = [];
    const translator = { async applyProjection(_e: unknown, p: unknown) {
      active++;
      maxActive = Math.max(maxActive, active);
      if (!blocked) {
        blocked = true;
        await new Promise<void>((resolve) => { release = resolve; });
      }
      applied.push((p as { value: number }).value);
      active--;
    } };
    const mapper: DeviceMapper = { deviceType: "Light", matterEndpoints: () => [], stateToAttributes: (_m, s) => ({ set: {}, applied: [], value: (s as unknown as { value: number }).value } as never), wireCommands: () => {} };
    const factory = { membersForDevice: () => [{ endpoint: {}, member: singleRef(DEVICE), translator }], setReachable: async () => {} } as unknown as EndpointFactory;
    const feed = new StateFeed({ factory, registry: { forType: () => mapper } as unknown as DeviceMapperRegistry, resolveDescriptor: () => descriptor });
    const pending = [1, 2, 3, 4, 5].map((n) => feed.apply({ ...stateMessage(n), canonicalState: { value: n } as never }));
    release();
    await Promise.all(pending);
    expect(applied).toEqual([1, 5]);
    expect(maxActive).toBe(1);
  });

  it("applies states for two devices and rejects an older sequence queued behind a newer one", async () => {
    const applied: string[] = [];
    const translator = { async applyProjection(_e: unknown, p: unknown) { applied.push((p as { id: string }).id); } };
    const mapper: DeviceMapper = { deviceType: "Light", matterEndpoints: () => [], stateToAttributes: (_m, s) => ({ set: {}, applied: [], id: (s as unknown as { id: string }).id } as never), wireCommands: () => {} };
    const factory = { membersForDevice: (id: string) => [{ endpoint: {}, member: singleRef(id), translator }], setReachable: async () => {} } as unknown as EndpointFactory;
    const feed = new StateFeed({ factory, registry: { forType: () => mapper } as unknown as DeviceMapperRegistry, resolveDescriptor: () => descriptor });
    const p1 = feed.apply({ ...stateMessage(1), canonicalState: { id: "a" } as never });
    const p2 = feed.apply({ ...stateMessage(2), logicalDeviceId: "bbbbbbbb-0000-0000-0000-000000000002", canonicalState: { id: "b" } as never });
    const stale = feed.apply({ ...stateMessage(1), canonicalState: { id: "old" } as never });
    await Promise.all([p1, p2, stale]);
    expect(applied).toEqual(["a", "b"]);
    expect((await stale).droppedReason).toBe("stale-sequence");
  });

  it("applies a fresh frame to each member endpoint", async () => {
    const { feed, translator } = makeFeed();
    const result = await feed.apply(stateMessage(1));
    expect(result.applied).toBe(true);
    expect(translator.applied).toHaveLength(1);
  });

  it("DROPS an out-of-order frame (sequenceNumber ≤ last applied)", async () => {
    const { feed, translator } = makeFeed();
    await feed.apply(stateMessage(5));
    const stale = await feed.apply(stateMessage(4));
    expect(stale.applied).toBe(false);
    expect(stale.droppedReason).toBe("stale-sequence");
    expect(translator.applied).toHaveLength(1);
  });

  it("DROPS a duplicate frame (equal sequenceNumber)", async () => {
    const { feed } = makeFeed();
    await feed.apply(stateMessage(5));
    const dup = await feed.apply(stateMessage(5));
    expect(dup.applied).toBe(false);
    expect(dup.droppedReason).toBe("stale-sequence");
  });

  it("applies an INCREASING sequence in order", async () => {
    const { feed, translator } = makeFeed();
    await feed.apply(stateMessage(1));
    await feed.apply(stateMessage(2));
    await feed.apply(stateMessage(3));
    expect(translator.applied).toHaveLength(3);
  });

  it("applies a new link's later-start sequence after the previous link", async () => {
    const { feed, translator } = makeFeed();
    const oldLinkStart = 1_800_000_000_000_000;
    await feed.apply(stateMessage(oldLinkStart));
    await feed.apply(stateMessage(oldLinkStart + 1));

    const laterLinkStart = oldLinkStart + 10_000;
    const firstNewLinkFrame = await feed.apply(stateMessage(laterLinkStart));
    const secondNewLinkFrame = await feed.apply(stateMessage(laterLinkStart + 1));

    expect(firstNewLinkFrame.applied).toBe(true);
    expect(secondNewLinkFrame.applied).toBe(true);
    expect(translator.applied).toHaveLength(4);
  });

  it("an availability transition updates reachable", async () => {
    const { feed, setReachable } = makeFeed();
    await feed.apply(stateMessage(1, "Offline"));
    expect(setReachable).toHaveBeenCalledWith(DEVICE, "Offline", undefined);
  });

  it("DROPS a frame for an un-exposed device (no descriptor) but records its sequence", async () => {
    const { feed } = makeFeed();
    const unknown: MatterBridgeStateMessage = { ...stateMessage(1), logicalDeviceId: "unknown-id" };
    const result = await feed.apply(unknown);
    expect(result.applied).toBe(false);
    expect(result.droppedReason).toBe("not-exposed");
  });

  it("forget() resets the sequence high-water so a re-expose starts fresh", async () => {
    const { feed, translator } = makeFeed();
    await feed.apply(stateMessage(5));
    feed.forget(DEVICE);
    const result = await feed.apply(stateMessage(1));
    expect(result.applied).toBe(true);
    expect(translator.applied).toHaveLength(2);
  });
});

describe("StateFeed — one member's failure does not cost the other members their state", () => {
  it("applies the remaining members and reports the failing one", async () => {
    const good = new TranslatorStub();
    const bad = {
      async applyProjection(): Promise<void> {
        throw new Error('Behavior "reeveRaw" is not present on this endpoint');
      },
    };
    const factory = {
      membersForDevice: (id: string) =>
        id === DEVICE
          ? [
              { endpoint: { id: "dev-ch1" }, member: channelRef(DEVICE, 1), translator: bad },
              { endpoint: { id: "dev-ch2" }, member: channelRef(DEVICE, 2), translator: good },
            ]
          : [],
      setReachable: async () => {},
    } as unknown as EndpointFactory;
    const mapper: DeviceMapper = {
      deviceType: "Light",
      matterEndpoints: () => [],
      stateToAttributes: () => ({ set: { onOff: { onOff: true } }, applied: [] }),
      wireCommands: () => {},
    };
    const registry = { forType: () => mapper } as unknown as DeviceMapperRegistry;
    const feed = new StateFeed({ factory, registry, resolveDescriptor: () => descriptor });

    const errors: unknown[][] = [];
    const original = console.error;
    console.error = (...args: unknown[]) => {
      errors.push(args);
    };
    try {
      const result = await feed.apply(stateMessage(1));
      expect(result.applied).toBe(true);
      expect(good.applied, "the sibling member still received its projection").toHaveLength(1);
      expect(errors.filter((e) => String(e[0]).includes("bridge.state_member_apply_failed"))).toHaveLength(1);
    } finally {
      console.error = original;
    }
  });
});
