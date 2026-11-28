import { describe, expect, it } from "vitest";

import { sceneControllerMapper } from "../src/matter/clusters/sceneControllerMapper.js";
import type { CapabilityAvailability, MatterBridgeExposeDevice } from "../src/protocol/index.js";

const ID = "11110000-2222-3333-4444-555566667777";
const cap = (key: string, kind: CapabilityAvailability["kind"]): CapabilityAvailability =>
  ({ key, kind, controllable: false, label: key, isCritical: false });

const dev: MatterBridgeExposeDevice = {
  logicalDeviceId: ID,
  friendlyName: "Remote",
  deviceType: "SceneController",
  availability: "Online",
  availabilityDescriptor: {
    deviceType: "SceneController",
    capabilities: [
      { ...cap("scenecontroller.channels", "Channel"), channels: [
        { number: 2, sourceId: "a", label: "Top", controllable: false },
        { number: 9, sourceId: "b", label: "Bottom", controllable: false },
      ] },
      cap("scenecontroller.batteryLevel", "Number"),
    ],
  },
};

describe("scene controller battery state", () => {
  it("the endpoint that composes PowerSource also receives battery state", () => {
    const plans = sceneControllerMapper.matterEndpoints(dev);
    const batteryPlan = plans.find((p) => (p.defaults as { powerSource?: unknown }).powerSource !== undefined)!;
    const projection = sceneControllerMapper.stateToAttributes(
      batteryPlan.member,
      { "scenecontroller.batteryLevel": { kind: "Number", number: 42 } },
      dev.availabilityDescriptor,
    );
    expect(JSON.stringify(projection)).toContain("batPercentRemaining");
  });
});
