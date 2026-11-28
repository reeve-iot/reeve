export const cameraMotionEventTypes = {
  detected: 'camera.motionDetected',
  started: 'camera.motionStarted',
  stopped: 'camera.motionStopped',
} as const

export const cameraMotionReporting = {
  repeatEveryMs: 2000,
  holdMs: 6000,
} as const
