import {
  CapabilityKind,
  type CapabilityAvailability,
  type DeviceCommandValue,
} from '../../../contracts/capabilityAvailability'
import { formatEnumLabel } from '../../../lib/enumLabel'
import { formatNumber } from '../../../lib/formatNumber'
import { expandChannelCapabilities } from '../controls/capabilityRendering'

export interface CriticalScope {
  deviceName: string
  capabilities: readonly CapabilityAvailability[] | 'unknown'
}

export interface CriticalCommandItem {
  deviceId: string
  deviceName: string
  capabilityKey: string
  capabilityLabel: string
  valueText: string
  identity: string
}

const GANG_KEY = /^(.+)\[\d+\]\./

function resolveCapability(
  capabilities: readonly CapabilityAvailability[],
  key: string,
): CapabilityAvailability | undefined {
  const exact = capabilities.find((cap) => cap.key === key)
    ?? expandChannelCapabilities(capabilities).find((cap) => cap.key === key)
  if (exact !== undefined) return exact
  const root = GANG_KEY.exec(key)?.[1]
  return root === undefined ? undefined : capabilities.find((cap) => cap.key === root)
}

function unitOf(capability: CapabilityAvailability | undefined): string | null {
  return capability !== undefined && capability.kind === CapabilityKind.Number ? capability.unit ?? null : null
}

function formatTypedValue(value: DeviceCommandValue, unit: string | null): string {
  switch (value.kind) {
    case CapabilityKind.Toggle:
      return value.boolValue ? 'On' : 'Off'
    case CapabilityKind.Number:
      return value.numberValue === undefined ? '' : formatNumber(value.numberValue, unit)
    case CapabilityKind.Enum:
      return formatEnumLabel(value.tokenValue)
    case CapabilityKind.TokenSet:
      return (value.tokensValue ?? []).length === 0 ? 'All' : (value.tokensValue ?? []).join(', ')
    case CapabilityKind.Color: {
      const color = value.colorValue
      if (color === undefined) return ''
      const hex = [color.red, color.green, color.blue].map((c) => c.toString(16).padStart(2, '0')).join('')
      return `#${hex.toUpperCase()}`
    }
    default:
      return value.tokenValue ?? value.textValue ?? ''
  }
}

function formatRawValue(value: unknown, unit: string | null): string {
  if (typeof value === 'boolean') return value ? 'On' : 'Off'
  if (typeof value === 'number') return formatNumber(value, unit)
  if (typeof value === 'string') return value
  if (Array.isArray(value)) return value.map(String).join(', ')
  return JSON.stringify(value) ?? ''
}

function itemFor(
  deviceId: string,
  scope: CriticalScope,
  key: string,
  formatValue: (capability: CapabilityAvailability | undefined) => string,
  exactValue: unknown,
): CriticalCommandItem | null {
  const capability = scope.capabilities === 'unknown' ? undefined : resolveCapability(scope.capabilities, key)
  if (scope.capabilities !== 'unknown' && capability?.isCritical !== true) return null
  return {
    deviceId,
    deviceName: scope.deviceName,
    capabilityKey: key,
    capabilityLabel: capability?.label || key,
    valueText: formatValue(capability),
    identity: JSON.stringify([deviceId, key, exactValue]),
  }
}

export function criticalItemsOfCommand(
  deviceId: string,
  scope: CriticalScope,
  values: readonly DeviceCommandValue[],
): CriticalCommandItem[] {
  return values.flatMap((value) => {
    const { key, ...exact } = value
    const item = itemFor(deviceId, scope, key, (cap) => formatTypedValue(value, unitOf(cap)), exact)
    return item === null ? [] : [item]
  })
}

export function criticalItemsOfValues(
  deviceId: string,
  scope: CriticalScope,
  values: Readonly<Record<string, unknown>>,
): CriticalCommandItem[] {
  return Object.entries(values).flatMap(([key, value]) => {
    const item = itemFor(deviceId, scope, key, (cap) => formatRawValue(value, unitOf(cap)), value)
    return item === null ? [] : [item]
  })
}

export function criticalRequestIdentity(items: readonly CriticalCommandItem[]): string {
  return items.map((item) => item.identity).sort().join('\n')
}
