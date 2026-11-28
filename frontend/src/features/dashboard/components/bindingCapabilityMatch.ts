import { CapabilityKind } from '../../../contracts/capabilityAvailability'
import {
  canonicalCapabilityCatalog,
  type CanonicalCapabilityDescriptor,
} from '../../../contracts/generated/canonicalDevices'

const catalog: Record<string, readonly CanonicalCapabilityDescriptor[]> = canonicalCapabilityCatalog

const descriptorsByKey: ReadonlyMap<string, CanonicalCapabilityDescriptor> = (() => {
  const map = new Map<string, CanonicalCapabilityDescriptor>()
  for (const descriptors of Object.values(catalog)) {
    for (const descriptor of descriptors) {
      if (!map.has(descriptor.key)) map.set(descriptor.key, descriptor)
    }
  }
  return map
})()

const keysByUnit: ReadonlyMap<string, ReadonlySet<string>> = (() => {
  const map = new Map<string, Set<string>>()
  for (const descriptor of descriptorsByKey.values()) {
    if (descriptor.kind !== CapabilityKind.Number || !descriptor.unit) continue
    const bucket = map.get(descriptor.unit) ?? new Set<string>()
    bucket.add(descriptor.key)
    map.set(descriptor.unit, bucket)
  }
  return map
})()

export function capabilityKeysMatching(capability: string): ReadonlySet<string> {
  const descriptor = descriptorsByKey.get(capability)
  if (!descriptor || descriptor.kind !== CapabilityKind.Number || !descriptor.unit) {
    return new Set([capability])
  }
  return new Set([capability, ...(keysByUnit.get(descriptor.unit) ?? [])])
}

interface CapabilityBearingDevice {
  availabilityDescriptor?: { capabilities: readonly { key: string }[] } | null
}

export function filterDevicesByCapability<T extends CapabilityBearingDevice>(
  devices: readonly T[],
  capability: string | undefined,
): T[] {
  if (!capability) return [...devices]
  const accepted = capabilityKeysMatching(capability)
  return devices.filter((device) => device.availabilityDescriptor?.capabilities.some((c) => accepted.has(c.key)))
}
