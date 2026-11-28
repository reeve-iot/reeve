import {
  CapabilityKind,
  canonicalEnum,
  canonicalNumber,
  canonicalOpenEnum,
  canonicalText,
  canonicalToggle,
  canonicalTokenSet,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import type { CapabilityModelEntry } from './capabilityRendering'

export function canonicalCommandForEntry(
  entry: CapabilityModelEntry,
  value: boolean | number | string | string[],
): DeviceCommandValue | null {
  switch (entry.kind) {
    case CapabilityKind.Toggle:
      return typeof value === 'boolean' ? canonicalToggle(entry.key, value) : null
    case CapabilityKind.Number:
      return typeof value === 'number' && Number.isFinite(value) ? canonicalNumber(entry.key, value) : null
    case CapabilityKind.Enum:
      return typeof value === 'string' ? canonicalEnum(entry.key, value) : null
    case CapabilityKind.OpenEnum:
      return typeof value === 'string' ? canonicalOpenEnum(entry.key, value) : null
    case CapabilityKind.Text:
      return typeof value === 'string' ? canonicalText(entry.key, value) : null
    case CapabilityKind.TokenSet:
      return Array.isArray(value) ? canonicalTokenSet(entry.key, value) : null
    default:
      return null
  }
}
