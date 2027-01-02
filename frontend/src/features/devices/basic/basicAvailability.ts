import { useMemo } from 'react'
import type { Device } from '../deviceStore'


export const UNAVAILABLE_LABEL = 'Unavailable'

export function isUnavailable(device: Device, declaredCount: number): boolean {
  if (isUnreachable(device.availability) || device.silent === true) return true
  if (isCamera(device) || isSceneController(device)) return false
  return declaredCount === 0 || device.canonicalState == null
}

export function isUnreachable(availability: string | null | undefined): boolean {
  if (typeof availability !== 'string') return false
  const folded = availability.trim().toLowerCase()
  return folded === 'offline' || folded === 'orphaned'
}

function isCamera(device: Device): boolean {
  return hasDeviceType(device, 'camera')
}

function isSceneController(device: Device): boolean {
  return hasDeviceType(device, 'scenecontroller')
}

function hasDeviceType(device: Device, folded: string): boolean {
  return typeof device.deviceType === 'string' && device.deviceType.trim().toLowerCase() === folded
}

const declaredCountByDescriptor = new WeakMap<object, number>()

function declaredCapabilityCount(
  descriptor: Device['availabilityDescriptor'],
): number {
  if (descriptor == null) return 0
  const cached = declaredCountByDescriptor.get(descriptor)
  if (cached !== undefined) return cached
  const count = (descriptor.capabilities ?? []).length
  declaredCountByDescriptor.set(descriptor, count)
  return count
}

export function isDeviceUnavailable(device: Device): boolean {
  return isUnavailable(device, declaredCapabilityCount(device.availabilityDescriptor))
}

export function useBasicUnavailable(device: Device): boolean {
  const descriptor = device.availabilityDescriptor
  const declaredCount = useMemo(() => declaredCapabilityCount(descriptor), [descriptor])
  return isUnavailable(device, declaredCount)
}

export function useBasicUnavailableSet(
  devices: readonly Device[],
): ReadonlySet<string> {
  return useMemo(() => {
    const unavailable = new Set<string>()
    for (const device of devices) {
      if (isDeviceUnavailable(device)) {
        unavailable.add(device.id)
      }
    }
    return unavailable
  }, [devices])
}
