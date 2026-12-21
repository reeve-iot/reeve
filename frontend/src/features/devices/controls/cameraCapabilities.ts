export const CameraCapabilityKeys = {
  streamState: 'camera.streamState',
  motion: 'camera.motion',
  motionDetection: 'camera.motionDetection',
  motionSensitivity: 'camera.motionSensitivity',
  privacyShutter: 'camera.privacyShutter',
  livestreamPrivacy: 'camera.livestreamPrivacy',
  recordingPrivacy: 'camera.recordingPrivacy',
  recording: 'camera.recording',
  snapshotRecording: 'camera.snapshotRecording',
  nightVision: 'camera.nightVision',
  nightVisionIllumination: 'camera.nightVisionIllumination',
  hdrMode: 'camera.hdrMode',
  imageFlipHorizontal: 'camera.imageFlipHorizontal',
  imageFlipVertical: 'camera.imageFlipVertical',
  imageRotation: 'camera.imageRotation',
  frameRate: 'camera.frameRate',
  pan: 'camera.pan',
  tilt: 'camera.tilt',
  zoom: 'camera.zoom',
  ptzPreset: 'camera.ptzPreset',
  ptzMoving: 'camera.ptzMoving',
  microphoneMuted: 'camera.microphoneMuted',
  microphoneVolume: 'camera.microphoneVolume',
  microphoneAgc: 'camera.microphoneAgc',
  speakerMuted: 'camera.speakerMuted',
  speakerVolume: 'camera.speakerVolume',
  twoWayTalk: 'camera.twoWayTalk',
  statusLight: 'camera.statusLight',
  statusLightBrightness: 'camera.statusLightBrightness',
  chimeEnabled: 'camera.chimeEnabled',
  chimeSound: 'camera.chimeSound',
  light: 'camera.light',
  lightBrightness: 'camera.lightBrightness',
} as const

const CameraStateOnlyKeys: readonly string[] = [
  CameraCapabilityKeys.streamState,
  CameraCapabilityKeys.motion,
  CameraCapabilityKeys.ptzMoving,
  CameraCapabilityKeys.twoWayTalk,
]

const stateOnly = new Set<string>(CameraStateOnlyKeys)

const alwaysBespoke: ReadonlySet<string> = new Set(
  Object.values(CameraCapabilityKeys).filter((key) => !stateOnly.has(key)),
)

export function cameraSkipKeys(
  isControllable: (key: string) => boolean | undefined,
): ReadonlySet<string> {
  const skip = new Set<string>(alwaysBespoke)
  for (const key of CameraStateOnlyKeys) {
    if (isControllable(key) === false) skip.add(key)
  }
  return skip
}
