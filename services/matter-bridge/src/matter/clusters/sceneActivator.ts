import { OnOffServer } from "@matter/main/behaviors/on-off";
import { OnOff } from "@matter/main/clusters/on-off";
import { OnOffPlugInUnitDevice } from "@matter/main/devices/on-off-plug-in-unit";
import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";

import type { MatterBridgeExposeDevice } from "../../protocol/index.js";
import type { EndpointPlan } from "../DeviceMapper.js";
import { getEndpointRuntime } from "../EndpointRuntime.js";
import { singleRef } from "../identifiers.js";

export const SCENE_KIND_KEY = "reeve.kind";
export const SCENE_KIND_VALUE = "scene";
export const SCENE_ID_KEY = "reeve.sceneId";

export function isSceneDevice(device: MatterBridgeExposeDevice): boolean {
  return (device.unmappedProperties ?? []).some(
    (p) => p.key === SCENE_KIND_KEY && p.currentValue === SCENE_KIND_VALUE,
  );
}

export function sceneIdOf(device: MatterBridgeExposeDevice): string {
  const id = (device.unmappedProperties ?? []).find((p) => p.key === SCENE_ID_KEY)?.currentValue;
  return id !== null && id !== undefined && id !== "" ? id : device.logicalDeviceId;
}

const SceneActivatorBase = OnOffServer.with(OnOff.Feature.Lighting);

export function makeSceneActivatorServer(sceneId: string): typeof SceneActivatorBase {
  class ReeveSceneActivatorServer extends SceneActivatorBase {
    override async on(): Promise<void> {
      const runtime = getEndpointRuntime(this.endpoint.id);
      if (runtime?.sceneSink !== undefined) {
        runtime.sceneSink.activate(sceneId, runtime.fabricIndex ?? 0);
      }
      await super.on();
      await super.off();
    }

    override async off(): Promise<void> {
      await super.off();
    }
  }
  return ReeveSceneActivatorServer;
}

export function sceneActivatorPlan(device: MatterBridgeExposeDevice): EndpointPlan {
  const sceneId = sceneIdOf(device);
  const type = OnOffPlugInUnitDevice.with(makeSceneActivatorServer(sceneId), BridgedDeviceBasicInformationServer);
  return {
    type,
    member: singleRef(device.logicalDeviceId),
    defaults: { onOff: { onOff: false } },
  };
}
