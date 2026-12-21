import { BridgedDeviceBasicInformationServer } from "@matter/main/behaviors/bridged-device-basic-information";
import { CameraDevice } from "@matter/main/devices/camera";
import { SnapshotCameraDevice } from "@matter/main/devices/snapshot-camera";
import type { CapabilityAvailabilityDescriptor, MatterBridgeExposeDevice } from "../../protocol/index.js";
import type {
  DeviceMapper,
  EndpointPlan,
  MapperContext,
  StateProjection,
} from "../DeviceMapper.js";
import {
  fullCameraDefaults,
  ReeveFullCameraServer,
  ReeveSnapshotCameraServer,
  snapshotCameraDefaults,
} from "./cameraAvStream.js";
import { ReeveWebRtcTransportProviderServer } from "./cameraWebRtc.js";
import { ReeveRawServer, reeveRawDefaults } from "./reeveRaw.js";
import { singleRef, type MemberRef } from "../identifiers.js";
import {
  CanonicalStateFrame,
  hasCapability,
  readNumber,
  readText,
  readToggle,
  StateBuilder,
} from "./mapperShared.js";

export const CAMERA_DEFAULT_ELIGIBLE = true;

type RawRead = "toggle" | "number" | "text";

const CAMERA_RAW_KEYS: ReadonlyArray<[string, string, RawRead]> = [
  ["camera.streamState", "streamState", "text"],
  ["camera.motion", "motion", "toggle"],
  ["camera.motionDetection", "motionDetection", "toggle"],
  ["camera.motionSensitivity", "motionSensitivity", "number"],
  ["camera.privacyShutter", "privacyShutter", "toggle"],
  ["camera.livestreamPrivacy", "livestreamPrivacy", "toggle"],
  ["camera.recordingPrivacy", "recordingPrivacy", "toggle"],
  ["camera.recording", "recording", "toggle"],
  ["camera.snapshotRecording", "snapshotRecording", "toggle"],
  ["camera.nightVision", "nightVision", "text"],
  ["camera.nightVisionIllumination", "nightVisionIllumination", "text"],
  ["camera.hdrMode", "hdrMode", "toggle"],
  ["camera.imageFlipHorizontal", "imageFlipHorizontal", "toggle"],
  ["camera.imageFlipVertical", "imageFlipVertical", "toggle"],
  ["camera.imageRotation", "imageRotation", "number"],
  ["camera.frameRate", "frameRate", "number"],
  ["camera.pan", "pan", "number"],
  ["camera.tilt", "tilt", "number"],
  ["camera.zoom", "zoom", "number"],
  ["camera.ptzPreset", "ptzPreset", "text"],
  ["camera.ptzMoving", "ptzMoving", "toggle"],
  ["camera.microphoneMuted", "microphoneMuted", "toggle"],
  ["camera.microphoneVolume", "microphoneVolume", "number"],
  ["camera.microphoneAgc", "microphoneAgc", "toggle"],
  ["camera.speakerMuted", "speakerMuted", "toggle"],
  ["camera.speakerVolume", "speakerVolume", "number"],
  ["camera.twoWayTalk", "twoWayTalk", "text"],
  ["camera.statusLight", "statusLight", "toggle"],
  ["camera.statusLightBrightness", "statusLightBrightness", "text"],
  ["camera.chimeEnabled", "chimeEnabled", "toggle"],
  ["camera.chimeSound", "chimeSound", "text"],
  ["camera.light", "light", "toggle"],
  ["camera.lightBrightness", "lightBrightness", "number"],
];

export class CameraMapper implements DeviceMapper {
  readonly deviceType = "Camera" as const;

  matterEndpoints(device: MatterBridgeExposeDevice, ctx?: MapperContext): readonly EndpointPlan[] {
    const withMedia = ctx?.hasWebRtcMediaPlane === true;
    const type = withMedia
      ? CameraDevice.with(
          BridgedDeviceBasicInformationServer,
          ReeveFullCameraServer,
          ReeveWebRtcTransportProviderServer,
          ReeveRawServer,
        )
      : SnapshotCameraDevice.with(BridgedDeviceBasicInformationServer, ReeveSnapshotCameraServer, ReeveRawServer);

    const defaults: Record<string, unknown> = {
      ...reeveRawDefaults([]),
      cameraAvStreamManagement: withMedia ? fullCameraDefaults() : snapshotCameraDefaults(),
      ...(withMedia ? { webRtcTransportProvider: { currentSessions: [] } } : {}),
    };
    return [{ type, member: singleRef(device.logicalDeviceId), defaults }];
  }

  stateToAttributes(
    _member: MemberRef,
    canonicalState: CanonicalStateFrame,
    descriptor: CapabilityAvailabilityDescriptor,
  ): StateProjection {
    const b = new StateBuilder();
    for (const [key, raw, read] of CAMERA_RAW_KEYS) {
      if (!hasCapability(descriptor, key)) {
        continue;
      }
      switch (read) {
        case "toggle": {
          const v = readToggle(canonicalState, key);
          if (v !== undefined) {
            b.rawEntry(raw, String(v));
          }
          break;
        }
        case "number": {
          const n = readNumber(canonicalState, key);
          if (n !== undefined) {
            b.rawEntry(raw, String(n));
          }
          break;
        }
        default: {
          const t = readText(canonicalState, key);
          if (t !== undefined) {
            b.rawEntry(raw, t);
          }
          break;
        }
      }
    }
    return b.build();
  }
}

export const cameraMapper = new CameraMapper();
