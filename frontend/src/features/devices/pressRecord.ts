import type { DeviceEventOccurredEvent } from '../../contracts/generated/devices'
import { DeviceCategory, normalizeDeviceCategory } from './deviceCategory'
import type { Device } from './deviceStore'
import { DIAL_ROTATED } from './dial'

function isLater(occurredAtUtc: string, recorded: { occurredAtUtc: string } | null | undefined): boolean {
  return !recorded || Date.parse(occurredAtUtc) > Date.parse(recorded.occurredAtUtc)
}

export function recordPress(device: Device, event: DeviceEventOccurredEvent): Device {
  if (normalizeDeviceCategory(device.deviceType) !== DeviceCategory.SceneController) return device
  const { occurredAtUtc, eventType, payload } = event
  const buttonIndex = payload.buttonIndex ?? null
  if (eventType === DIAL_ROTATED) {
    return isLater(occurredAtUtc, device.lastRotation)
      ? { ...device, lastRotation: { occurredAtUtc, buttonIndex, steps: payload.steps ?? null } }
      : device
  }
  return isLater(occurredAtUtc, device.lastEvent) ? { ...device, lastEvent: { occurredAtUtc, buttonIndex } } : device
}
