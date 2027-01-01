import type { CanonicalCapabilityStateValue } from '../../../contracts/capabilityAvailability'
import type { TypedDeviceDetail } from '../../../contracts/typedDeviceContracts'

export function ownValue<T>(record: Readonly<Record<string, T>> | null | undefined, key: string): T | undefined {
  return record && Object.hasOwn(record, key) ? record[key] : undefined
}

function canonicalValue(entry: CanonicalCapabilityStateValue, raw: () => unknown): unknown {
  switch (entry.kind) {
    case 'Toggle':
      return entry.toggle
    case 'Number':
      return entry.number
    case 'Enum':
    case 'Text':
    case 'OpenEnum':
      return entry.text
    case 'Color':
      return entry.color
    default:
      return raw()
  }
}

export function legacyValue(device: Pick<TypedDeviceDetail, 'canonicalState' | 'state'>, key: string): unknown {
  const raw = () => ownValue<unknown>(device.state, key)
  const entry = ownValue(device.canonicalState, key)
  return (entry ? canonicalValue(entry, raw) : raw()) ?? undefined
}
