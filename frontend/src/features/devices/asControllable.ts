import { isUnreachable } from './basic/basicAvailability'

export function asControllable<D extends { availability: string; canonicalState?: object | null; availabilityDescriptor?: unknown }>(
  device: D,
): D {
  return device.canonicalState == null && isUnreachable(device.availability)
    ? { ...device, availabilityDescriptor: null }
    : device
}
