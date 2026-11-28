const epochs = new Map<string, number>()

export function noteDevicePush(deviceId: string) {
  epochs.set(deviceId, (epochs.get(deviceId) ?? 0) + 1)
}

export function devicePushEpoch(deviceId: string): number {
  return epochs.get(deviceId) ?? 0
}
