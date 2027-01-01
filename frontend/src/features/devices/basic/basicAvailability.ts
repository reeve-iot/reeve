import { useMemo } from 'react'

import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'

export const UNAVAILABLE_LABEL = 'Unavailable'

export function isUnavailable(device: TypedDeviceSummary, declaredCount: number): boolean {
  if (isUnreachable(device.availability) || device.silent === true) return true
  if (isCamera(device) || isSceneController(device)) return false
  return declaredCount === 0 || device.canonicalState == null
}

export function isUnreachable(availability: string | null | undefined): boolean {
  if (typeof availability !== 'string') return false
  const folded = availability.trim().toLowerCase()
  return folded === 'offline' || folded === 'orphaned'
}

function isCamera(device: TypedDeviceSummary): boolean {
  return hasDeviceType(device, 'camera')
}

function isSceneController(device: TypedDeviceSummary): boolean {
  return hasDeviceType(device, 'scenecontroller')
}

function hasDeviceType(device: TypedDeviceSummary, folded: string): boolean {
  return typeof device.deviceType === 'string' && device.deviceType.trim().toLowerCase() === folded
}

const declaredCountByDescriptor = new WeakMap<object, number>()

function declaredCapabilityCount(
  descriptor: TypedDeviceSummary['availabilityDescriptor'],
): number {
  if (descriptor == null) return 0
  const cached = declaredCountByDescriptor.get(descriptor)
  if (cached !== undefined) return cached
  const count = (descriptor.capabilities ?? []).length
  declaredCountByDescriptor.set(descriptor, count)
  return count
}

export function isDeviceUnavailable(device: TypedDeviceSummary): boolean {
  return isUnavailable(device, declaredCapabilityCount(device.availabilityDescriptor))
}

export function useBasicUnavailable(device: TypedDeviceSummary): boolean {
  const descriptor = device.availabilityDescriptor
  const declaredCount = useMemo(() => declaredCapabilityCount(descriptor), [descriptor])
  return isUnavailable(device, declaredCount)
}

export function useBasicUnavailableSet(
  devices: readonly TypedDeviceSummary[],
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
