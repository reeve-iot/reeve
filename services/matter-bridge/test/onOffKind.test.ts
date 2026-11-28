import { describe, expect, it } from "vitest";

import { ExposureStore, InMemoryExposurePersistence } from "../src/bridge/ExposureStore.js";
import { outletMapper } from "../src/matter/clusters/outletMapper.js";
import { switchMapper } from "../src/matter/clusters/switchMapper.js";
import type { DeviceMapper } from "../src/matter/DeviceMapper.js";
import type { MatterBridgeExposeDevice, OnOffKind } from "../src/protocol/index.js";

const ON_OFF_LIGHT = 0x0100;
const ON_OFF_PLUG_IN_UNIT = 0x010a;
const MOUNTED_ON_OFF_CONTROL = 0x010f;
const ID = "33330000-2222-3333-4444-555566667777";

function gangDevice(deviceType: "Switch" | "Outlet", gangs: number, onOffKind?: OnOffKind): MatterBridgeExposeDevice {
  const root = deviceType === "Switch" ? "switch" : "outlet";
  return {
    logicalDeviceId: ID,
    friendlyName: "Device",
    deviceType,
    availability: "Online",
    availabilityDescriptor: {
      deviceType,
      capabilities: [
        {
          key: `${root}.channels`,
          kind: "Channel",
          controllable: true,
          label: "Channels",
          isCritical: false,
          channels: Array.from({ length: gangs }, (_, number) => ({ number, label: `G${number}`, controllable: true })),
        },
      ],
    },
    ...(onOffKind !== undefined ? { onOffKind } : {}),
  };
}

function matterTypes(mapper: DeviceMapper, device: MatterBridgeExposeDevice): number[] {
  return mapper.matterEndpoints(device).map((plan) => plan.type.deviceType as number);
}

describe("Switch/Outlet Matter device type", () => {
  it("a Switch without an override is a mounted control with its plug subset on every gang", () => {
    expect(matterTypes(switchMapper, gangDevice("Switch", 3))).toEqual([MOUNTED_ON_OFF_CONTROL, MOUNTED_ON_OFF_CONTROL, MOUNTED_ON_OFF_CONTROL]);
  });

  it("a Switch overridden to light stays an On/Off Light on every gang", () => {
    expect(matterTypes(switchMapper, gangDevice("Switch", 2, "light"))).toEqual([ON_OFF_LIGHT, ON_OFF_LIGHT]);
  });

  it("a Switch overridden to plug is an On/Off Plug-in Unit on every gang", () => {
    expect(matterTypes(switchMapper, gangDevice("Switch", 2, "plug"))).toEqual([ON_OFF_PLUG_IN_UNIT, ON_OFF_PLUG_IN_UNIT]);
  });

  it("a Switch overridden to switch uses mounted control on every gang", () => {
    expect(matterTypes(switchMapper, gangDevice("Switch", 2, "switch"))).toEqual([MOUNTED_ON_OFF_CONTROL, MOUNTED_ON_OFF_CONTROL]);
  });

  it("an Outlet is a plug by default and a light when overridden", () => {
    expect(matterTypes(outletMapper, gangDevice("Outlet", 2))).toEqual([ON_OFF_PLUG_IN_UNIT, ON_OFF_PLUG_IN_UNIT]);
    expect(matterTypes(outletMapper, gangDevice("Outlet", 2, "light"))).toEqual([ON_OFF_LIGHT, ON_OFF_LIGHT]);
  });

  it("an Outlet overridden to switch uses mounted control on every gang", () => {
    expect(matterTypes(outletMapper, gangDevice("Outlet", 2, "switch"))).toEqual([MOUNTED_ON_OFF_CONTROL, MOUNTED_ON_OFF_CONTROL]);
  });

  it("an unrecognised kind from the wire gets the type's default, not a plug", () => {
    const unknownSwitch = { ...gangDevice("Switch", 1), onOffKind: "dimmer" } as unknown as MatterBridgeExposeDevice;
    const unknownOutlet = { ...gangDevice("Outlet", 1), onOffKind: "Light" } as unknown as MatterBridgeExposeDevice;
    expect(matterTypes(switchMapper, unknownSwitch)).toEqual([MOUNTED_ON_OFF_CONTROL]);
    expect(matterTypes(outletMapper, unknownOutlet)).toEqual([ON_OFF_PLUG_IN_UNIT]);
  });

  it("changing the override rebuilds the device so the endpoint takes the new type", async () => {
    const store = new ExposureStore(new InMemoryExposurePersistence());
    await store.load();
    const lightSwitch = gangDevice("Switch", 1, "light");
    expect((await store.applyAdd(lightSwitch)).rebuilt).toBe(true);
    expect((await store.applyAdd(lightSwitch)).rebuilt).toBe(false);

    const plugSwitch = gangDevice("Switch", 1, "plug");
    expect((await store.applyAdd(plugSwitch)).rebuilt).toBe(true);
    expect(matterTypes(switchMapper, store.get(ID)!)).toEqual([ON_OFF_PLUG_IN_UNIT]);

    const snapshot = await store.applySnapshot({ revision: 2, devices: [lightSwitch] });
    expect(snapshot.toAdd.map((d) => d.logicalDeviceId)).toEqual([ID]);
    expect(matterTypes(switchMapper, store.get(ID)!)).toEqual([ON_OFF_LIGHT]);
  });

  it("rebuilds a Switch from an explicit override back to the default mounted control type", async () => {
    const store = new ExposureStore(new InMemoryExposurePersistence());
    await store.load();
    const light = gangDevice("Switch", 1, "light");
    expect((await store.applyAdd(light)).rebuilt).toBe(true);
    expect(matterTypes(switchMapper, store.get(ID)!)).toEqual([ON_OFF_LIGHT]);

    const unset = gangDevice("Switch", 1);
    expect((await store.applyAdd(unset)).rebuilt).toBe(true);
    expect(matterTypes(switchMapper, store.get(ID)!)).toEqual([MOUNTED_ON_OFF_CONTROL]);
  });
});
