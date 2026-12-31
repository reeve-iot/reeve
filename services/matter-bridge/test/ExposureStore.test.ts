import { describe, expect, it, vi } from "vitest";
import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";

import {
  ExposureStore,
  InMemoryExposurePersistence,
} from "../src/bridge/ExposureStore.js";
import type {
  MatterBridgeExposeDevice,
  MatterBridgeExposeSnapshot,
} from "../src/protocol/index.js";
import { FileExposurePersistence } from "../src/bridge/FileExposurePersistence.js";

function device(id: string, friendlyName = "Lamp", deviceType = "Light"): MatterBridgeExposeDevice {
  return {
    logicalDeviceId: id,
    friendlyName,
    deviceType: deviceType as MatterBridgeExposeDevice["deviceType"],
    availability: "Online",
    availabilityDescriptor: {
      deviceType: deviceType as MatterBridgeExposeDevice["deviceType"],
      capabilities: [{ key: "light.isOn", kind: "Toggle", controllable: true, label: "On", isCritical: false }],
    },
  };
}

function snapshot(revision: number, devices: MatterBridgeExposeDevice[]): MatterBridgeExposeSnapshot {
  return { revision, devices };
}

async function loadedStore(
  persistence = new InMemoryExposurePersistence(),
): Promise<{ store: ExposureStore; persistence: InMemoryExposurePersistence }> {
  const store = new ExposureStore(persistence);
  await store.load();
  return { store, persistence };
}

const A = "aaaaaaaa-0000-0000-0000-000000000001";
const B = "bbbbbbbb-0000-0000-0000-000000000002";

describe("ExposureStore — revision gating", () => {
  it("round-trips the last built device-type list and forgets it when its endpoint is erased", async () => {
    const directory = mkdtempSync(join(tmpdir(), "mb-exposure-types-"));
    const persistence = FileExposurePersistence.under(directory);
    const first = new ExposureStore(persistence);
    await first.load();
    const list = [{ deviceType: 0x010f, revision: 2 }, { deviceType: 0x010a, revision: 4 }, { deviceType: 0x0013, revision: 1 }];
    await first.recordDeviceTypeList("dev-a-ch0", list);
    await first.applySnapshot(snapshot(1, [device(A)]));

    const restored = new ExposureStore(persistence);
    await restored.load();
    expect(restored.deviceTypeList("dev-a-ch0")).toEqual(list);
    await restored.forgetDeviceTypeList("dev-a-ch0");
    const afterErase = new ExposureStore(persistence);
    await afterErase.load();
    expect(afterErase.deviceTypeList("dev-a-ch0")).toBeUndefined();
    rmSync(directory, { recursive: true, force: true });
  });

  it("serializes overlapping mutations so the latest complete document reaches disk without throwing", async () => {
    const directory = mkdtempSync(join(tmpdir(), "mb-exposure-race-"));
    const persistence = FileExposurePersistence.under(directory);
    const store = new ExposureStore(persistence);
    await store.load();
    const list = [{ deviceType: 0x010f, revision: 2 }, { deviceType: 0x010a, revision: 4 }];

    await expect(Promise.all([
      store.recordDeviceTypeList("dev-a-ch0", list),
      store.applyAdd(device(A, "Newest")),
    ])).resolves.toBeDefined();

    const restored = new ExposureStore(persistence);
    await restored.load();
    expect(restored.get(A)?.friendlyName).toBe("Newest");
    expect(restored.deviceTypeList("dev-a-ch0")).toEqual(list);
    rmSync(directory, { recursive: true, force: true });
  });

  it("does not save an unchanged device-type list", async () => {
    const save = vi.fn(async (_doc: { lastApplied: number; devices: Record<string, MatterBridgeExposeDevice> }) => {});
    const store = new ExposureStore({ load: async () => undefined, save });
    await store.load();
    const list = [{ deviceType: 0x010f, revision: 2 }];
    await store.recordDeviceTypeList("dev-a-ch0", list);
    await store.recordDeviceTypeList("dev-a-ch0", list);
    expect(save).toHaveBeenCalledTimes(1);
  });

  it("contains bookkeeping save failures so endpoint record and forget operations resolve", async () => {
    const save = vi.fn().mockRejectedValue(new Error("disk unavailable"));
    const store = new ExposureStore({ load: async () => undefined, save });
    const error = vi.spyOn(console, "error").mockImplementation(() => {});
    await store.load();
    await expect(store.recordDeviceTypeList("dev-a-ch0", [{ deviceType: 0x010f, revision: 2 }])).resolves.toBeUndefined();
    await expect(store.forgetDeviceTypeList("dev-a-ch0")).resolves.toBeUndefined();
    expect(save).toHaveBeenCalledTimes(2);
    error.mockRestore();
  });

  it("persists only when snapshot exposure content changes", async () => {
    const save = vi.fn(async (_doc: { lastApplied: number; devices: Record<string, MatterBridgeExposeDevice> }) => {});
    const store = new ExposureStore({ load: async () => undefined, save });
    await store.load();

    await store.applySnapshot(snapshot(1, [device(A, "Lamp")]));
    await store.applySnapshot(snapshot(2, [device(A, "Lamp")]));
    expect(save).toHaveBeenCalledTimes(1);

    const liveUpdate = { ...device(A, "Lamp"), availability: "Offline" as const, canonicalState: { "light.isOn": { kind: "Toggle" as const, toggle: true } } };
    await store.applySnapshot(snapshot(2, [liveUpdate]));
    expect(save).toHaveBeenCalledTimes(1);

    await store.applySnapshot(snapshot(3, [device(A, "Renamed")]));
    expect(save).toHaveBeenCalledTimes(2);
    await store.applySnapshot(snapshot(4, [device(A, "Renamed"), device(B)]));
    expect(save).toHaveBeenCalledTimes(3);
    await store.applySnapshot(snapshot(5, [device(B)]));
    expect(save).toHaveBeenCalledTimes(4);
  });

  it("takes the current silence over to the shape it keeps for an offline device", async () => {
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(1, [{ ...device(A), silent: true }]));

    await store.applySnapshot(snapshot(2, [{ ...device(A), availability: "Offline", silent: false }]));
    expect(store.get(A)).toMatchObject({ availability: "Offline", silent: false });

    await store.applyAdd({ ...device(A), availability: "Offline" });
    expect(store.get(A)).not.toHaveProperty("silent");
  });

  it("retries a failed save when the identical snapshot arrives again", async () => {
    const save = vi.fn().mockRejectedValueOnce(new Error("disk unavailable")).mockResolvedValue(undefined);
    const store = new ExposureStore({ load: async () => undefined, save });
    const error = vi.spyOn(console, "error").mockImplementation(() => {});
    await store.load();

    const added = await store.applySnapshot(snapshot(1, [device(A)]));
    expect(added.toAdd.map((item) => item.logicalDeviceId)).toEqual([A]);
    expect(added.toRemove).toEqual([]);
    const replay = await store.applySnapshot(snapshot(2, [device(A)]));
    expect(save).toHaveBeenCalledTimes(2);
    expect(replay.toAdd).toEqual([]);
    error.mockRestore();
  });

  it("applies endpoint additions and removals when persistence fails", async () => {
    const persistence = new InMemoryExposurePersistence({ lastApplied: 0, devices: { [A]: device(A) } });
    const save = vi.fn().mockRejectedValue(new Error("disk unavailable"));
    const store = new ExposureStore({ load: () => persistence.load(), save });
    const error = vi.spyOn(console, "error").mockImplementation(() => {});
    await store.load();

    const result = await store.applySnapshot(snapshot(1, [device(B)]));
    expect(result.toAdd.map((item) => item.logicalDeviceId)).toEqual([B]);
    expect(result.toRemove).toEqual([A]);
    error.mockRestore();
  });

  it("applies the first snapshot and persists lastApplied", async () => {
    const { store, persistence } = await loadedStore();
    const result = await store.applySnapshot(snapshot(5, [device(A)]));
    expect(result.applied).toBe(true);
    expect(result.toAdd.map((d) => d.logicalDeviceId)).toEqual([A]);
    expect(store.lastApplied).toBe(5);
    expect(persistence.current?.lastApplied).toBe(5);
  });

  it("an IDENTICAL snapshot is a no-op through the fingerprint diff, with no revision gate involved", async () => {
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(5, [device(A)]));

    const replay = await store.applySnapshot(snapshot(5, [device(A)]));

    expect(replay.toAdd).toHaveLength(0);
    expect(replay.toRemove).toHaveLength(0);
    expect(store.devices).toHaveLength(1);
  });

  it("a snapshot with a LOWER revision still applies — the authoritative set is the set, not the number", async () => {
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(165, [device(A)]));

    const applied = await store.applySnapshot(snapshot(1, [device(A), device(B)]));

    expect(applied.toAdd.map((d) => d.logicalDeviceId)).toEqual([B]);
    expect(store.devices.map((d) => d.logicalDeviceId).sort()).toEqual([A, B].sort());
  });

  it("applies a higher revision and diffs add/remove", async () => {
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(1, [device(A)]));
    const next = await store.applySnapshot(snapshot(2, [device(B)]));
    expect(next.applied).toBe(true);
    expect(next.toAdd.map((d) => d.logicalDeviceId)).toEqual([B]);
    expect(next.toRemove).toEqual([A]);
  });

  it("does NOT re-add an unchanged device across snapshots", async () => {
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(1, [device(A)]));
    const same = await store.applySnapshot(snapshot(2, [device(A)]));
    expect(same.applied).toBe(true);
    expect(same.toAdd).toHaveLength(0);
    expect(same.toRemove).toHaveLength(0);
  });

  it("re-adds a device whose DESCRIPTOR changed (rebuild)", async () => {
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(1, [device(A, "Lamp")]));
    const renamed = await store.applySnapshot(snapshot(2, [device(A, "Bright Lamp")]));
    expect(renamed.toAdd.map((d) => d.logicalDeviceId)).toEqual([A]);
  });
});

describe("ExposureStore — deltas", () => {
  it("applyAdd builds a new device and rebuilds a changed one but not an identical re-add", async () => {
    const { store } = await loadedStore();
    expect((await store.applyAdd(device(A, "Lamp"))).rebuilt).toBe(true);
    expect((await store.applyAdd(device(A, "Lamp"))).rebuilt).toBe(false);
    expect((await store.applyAdd(device(A, "Renamed"))).rebuilt).toBe(true);
  });

  it("applyRemove removes a present id and is a no-op for an absent id", async () => {
    const { store } = await loadedStore();
    await store.applyAdd(device(A));
    expect((await store.applyRemove(A)).removed).toBe(true);
    expect((await store.applyRemove(A)).removed).toBe(false);
  });

  it("deltas do NOT advance the snapshot revision", async () => {
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(7, [device(A)]));
    await store.applyAdd(device(B));
    expect(store.lastApplied).toBe(7);
  });
});

describe("ExposureStore — restart rebuild", () => {
  it("a new store loads the persisted devices (the rebuild source that keeps endpoint ids stable)", async () => {
    const persistence = new InMemoryExposurePersistence();
    const first = new ExposureStore(persistence);
    await first.load();
    await first.applySnapshot(snapshot(3, [device(A), device(B)]));

    const reloaded = new ExposureStore(persistence);
    const doc = await reloaded.load();

    expect(reloaded.devices.map((d) => d.logicalDeviceId).sort()).toEqual([A, B].sort());

    expect(doc.lastApplied).toBe(0);
  });

  it("accepts revision 1 from a fresh backend link even though a much higher revision was persisted", async () => {
    const persistence = new InMemoryExposurePersistence();
    const first = new ExposureStore(persistence);
    await first.load();
    for (let rev = 1; rev <= 165; rev++) {
      await first.applySnapshot(snapshot(rev, [device(A)]));
    }
    expect(first.lastApplied).toBe(165);

    const reloaded = new ExposureStore(persistence);
    await reloaded.load();
    const applied = await reloaded.applySnapshot(snapshot(1, [device(A), device(B)]));

    expect(applied.toAdd.map((d) => d.logicalDeviceId)).toEqual([B]);
    expect(reloaded.devices.map((d) => d.logicalDeviceId).sort()).toEqual([A, B].sort());
  });
});

describe("ExposureStore — the revision is diagnostic only", () => {
  it("records the last revision seen without gating on it", async () => {
    const store = new ExposureStore(new InMemoryExposurePersistence());
    await store.load();

    await store.applySnapshot(snapshot(10, [device(A), device(B)]));
    expect(store.lastApplied).toBe(10);

    await store.applySnapshot(snapshot(2, [device(A)]));
    expect(store.lastApplied).toBe(2);
    expect(store.devices.map((d) => d.logicalDeviceId)).toEqual([A]);
  });

});

describe("ExposureStore — a raw-property VALUE is runtime state, not endpoint shape", () => {
  function withRaw(
    base: MatterBridgeExposeDevice,
    props: Array<{ key: string; currentValue: string | null }>,
  ): MatterBridgeExposeDevice {
    return {
      ...base,
      unmappedProperties: props.map((p) => ({
        key: p.key,
        valueType: "String" as const,
        currentValue: p.currentValue,
        writable: false,
      })),
    };
  }

  function outlet(id: string): MatterBridgeExposeDevice {
    return {
      logicalDeviceId: id,
      friendlyName: "Gniazdko Balkon",
      deviceType: "Outlet",
      availability: "Online",
      availabilityDescriptor: {
        deviceType: "Outlet",
        capabilities: [
          {
            key: "outlet.channels",
            kind: "Channel",
            controllable: true,
            label: "Channels",
            channelLabels: [{ index: 1, label: "Lampki balkon" }],
            isCritical: false,
          },
        ],
      },
    };
  }

  function unknownRaw(id: string, props: Array<{ key: string; currentValue: string | null }>): MatterBridgeExposeDevice {
    return withRaw(
      {
        logicalDeviceId: id,
        friendlyName: "Raw thing",
        deviceType: "Unknown",
        availability: "Online",
        availabilityDescriptor: { deviceType: "Unknown", capabilities: [] },
      },
      props,
    );
  }

  it("a changed linkquality does NOT re-declare a mapped device (no endpoint rebuild)", async () => {
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(1, [withRaw(outlet(A), [{ key: "linkquality", currentValue: "51" }])]));

    const next = await store.applySnapshot(
      snapshot(2, [withRaw(outlet(A), [{ key: "linkquality", currentValue: "61" }])]),
    );

    expect(next.toAdd).toHaveLength(0);
    expect(next.toRemove).toHaveLength(0);
    expect(store.get(A)?.unmappedProperties?.[0]?.currentValue).toBe("61");
  });

  it("the same holds for an expose/add delta", async () => {
    const { store } = await loadedStore();
    await store.applyAdd(withRaw(outlet(A), [{ key: "linkquality", currentValue: "51" }]));

    const again = await store.applyAdd(withRaw(outlet(A), [{ key: "linkquality", currentValue: "61" }]));

    expect(again.rebuilt).toBe(false);
  });

  it("a NEW raw key still re-declares (the property SET is endpoint shape)", async () => {
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(1, [withRaw(outlet(A), [{ key: "linkquality", currentValue: "51" }])]));

    const next = await store.applySnapshot(
      snapshot(2, [
        withRaw(outlet(A), [
          { key: "linkquality", currentValue: "51" },
          { key: "childLock", currentValue: "unlocked" },
        ]),
      ]),
    );

    expect(next.toAdd.map((d) => d.logicalDeviceId)).toEqual([A]);
  });

  it("an Unknown raw device DOES re-declare on a value change — its values seed the Reeve Raw entries", async () => {
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(1, [unknownRaw(B, [{ key: "mediaTitle", currentValue: "one" }])]));

    const next = await store.applySnapshot(snapshot(2, [unknownRaw(B, [{ key: "mediaTitle", currentValue: "two" }])]));

    expect(next.toAdd.map((d) => d.logicalDeviceId)).toEqual([B]);
  });

  it("a SceneController re-declares on a button-marker change but not on other raw noise", async () => {
    const base: MatterBridgeExposeDevice = {
      logicalDeviceId: A,
      friendlyName: "Przycisk Balkon",
      deviceType: "SceneController",
      availability: "Online",
      availabilityDescriptor: { deviceType: "SceneController", capabilities: [] },
    };
    const { store } = await loadedStore();
    await store.applySnapshot(
      snapshot(1, [withRaw(base, [{ key: "buttonCount", currentValue: "2" }, { key: "linkquality", currentValue: "51" }])]),
    );

    const noise = await store.applySnapshot(
      snapshot(2, [withRaw(base, [{ key: "buttonCount", currentValue: "2" }, { key: "linkquality", currentValue: "61" }])]),
    );
    expect(noise.toAdd).toHaveLength(0);

    const grew = await store.applySnapshot(
      snapshot(3, [withRaw(base, [{ key: "buttonCount", currentValue: "4" }, { key: "linkquality", currentValue: "61" }])]),
    );
    expect(grew.toAdd.map((d) => d.logicalDeviceId)).toEqual([A]);
  });

  it("a scene pseudo-device re-declares when its marker changes", async () => {
    const scene = (sceneId: string): MatterBridgeExposeDevice =>
      unknownRaw(B, [
        { key: "reeve.kind", currentValue: "scene" },
        { key: "reeve.sceneId", currentValue: sceneId },
      ]);
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(1, [scene("11111111-0000-0000-0000-000000000001")]));

    const next = await store.applySnapshot(snapshot(2, [scene("22222222-0000-0000-0000-000000000002")]));

    expect(next.toAdd.map((d) => d.logicalDeviceId)).toEqual([B]);
  });
});

describe("ExposureStore — an exposed device that goes Offline keeps its shape", () => {
  const props = [{ key: "linkquality", valueType: "Number", currentValue: "120", writable: false }] as const;
  const buttons = [{ key: "buttonCount", valueType: "Number", currentValue: "3", writable: false }] as const;
  const emptyDescriptor = (type: string) => ({ deviceType: type, capabilities: [] }) as MatterBridgeExposeDevice["availabilityDescriptor"];

  function offlineOf(online: MatterBridgeExposeDevice): MatterBridgeExposeDevice {
    const { unmappedProperties: _drop, canonicalState: _state, ...rest } = online;
    return { ...rest, availability: "Offline", availabilityDescriptor: emptyDescriptor(online.deviceType) };
  }

  it.each([
    ["a typed device with an unmapped property", { ...device(A), unmappedProperties: [...props] }],
    ["a raw Unknown device", { ...device(A, "Raw", "Unknown"), unmappedProperties: [...props] }],
    ["a SceneController with the button marker", { ...device(A, "Remote", "SceneController"), unmappedProperties: [...buttons] }],
    ["a plain light", device(A)],
  ] as [string, MatterBridgeExposeDevice][])("does not rebuild %s", async (_name, online) => {
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(1, [online]));

    const result = await store.applySnapshot(snapshot(2, [offlineOf(online)]));

    expect(result.toAdd).toHaveLength(0);
    expect(result.toRemove).toHaveLength(0);
    expect(store.get(A)?.availabilityDescriptor).toEqual(online.availabilityDescriptor);
    expect(store.get(A)?.availability).toBe("Offline");
  });

  it("does not rebuild a device that returns Online with the same shape", async () => {
    const online = { ...device(A), unmappedProperties: [...props] };
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(1, [online]));
    await store.applySnapshot(snapshot(2, [offlineOf(online)]));

    const result = await store.applySnapshot(snapshot(3, [online]));

    expect(result.toAdd).toHaveLength(0);
    expect(result.toRemove).toHaveLength(0);
    expect(store.get(A)?.availability).toBe("Online");
  });

  it("rebuilds as usual when the device returns Online with a different shape", async () => {
    const { store } = await loadedStore();
    await store.applySnapshot(snapshot(1, [{ ...device(A), unmappedProperties: [...props] }]));
    await store.applySnapshot(snapshot(2, [offlineOf(device(A))]));

    const result = await store.applySnapshot(snapshot(3, [device(A, "Renamed")]));

    expect(result.toAdd.map((d) => d.logicalDeviceId)).toEqual([A]);
  });

  it("exposes a device first seen Offline, from the descriptor the host fell back to", async () => {
    const { store } = await loadedStore();

    const result = await store.applySnapshot(snapshot(1, [{ ...device(A), availability: "Offline" }]));

    expect(result.toAdd.map((d) => d.logicalDeviceId)).toEqual([A]);
  });
});
