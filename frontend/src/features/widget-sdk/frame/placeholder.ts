import {
  canonicalCapabilityCatalog,
  canonicalChannelMembers,
  type CanonicalCapabilityDescriptor,
} from '../../../contracts/generated/canonicalDevices'
import { channelMemberKey } from '../../devices/controls/channelMembers'
import type { DeviceCapability, DeviceChannel, DeviceValue } from '../contract/frame'

const CHANNELS: readonly DeviceChannel[] = [1, 2].map((number) => ({
  number,
  label: `Channel ${number}`,
  controllable: true,
}))

const TYPICAL_BY_UNIT: Readonly<Record<string, number>> = {
  ampere: 1.5,
  celsius: 21.5,
  degree: 90,
  hectopascal: 1013,
  kelvin: 2700,
  lux: 300,
  microgram_per_cubic_meter: 8,
  percent: 60,
  ppm: 600,
  second: 90,
  volt: 230,
  watt: 120,
  watt_hour: 3400,
}

const ON_BY_DEFAULT = /(isOn|enabled)$/i

const HARMLESS: Readonly<Record<string, DeviceValue>> = {
  'sensor.carbonMonoxide': 0,
  'smokecodetector.coPpm': 0,
  'gasdetector.gasConcentration': 0,
  'appliance.error': '',
  'evcharger.fault': '',
}

const catalogue: readonly CanonicalCapabilityDescriptor[] = Object.values<readonly CanonicalCapabilityDescriptor[]>(
  canonicalCapabilityCatalog,
).flat()

const channelMembers: readonly CanonicalCapabilityDescriptor[] = Object.values<readonly CanonicalCapabilityDescriptor[]>(
  canonicalChannelMembers,
)
  .flat()
  .flatMap((member) => {
    const [root, name] = member.key.split('[].')
    return CHANNELS.map(({ number }) => ({ ...member, key: channelMemberKey(root, number, name) }))
  })

function placeholderValue(descriptor: CanonicalCapabilityDescriptor): DeviceValue | undefined {
  if (descriptor.isCommand) return undefined
  switch (descriptor.kind) {
    case 'Toggle':
      return ON_BY_DEFAULT.test(descriptor.key)
    case 'Number': {
      const { unit = '', min = -Infinity, max = Infinity } = descriptor
      return Math.min(max, Math.max(min, TYPICAL_BY_UNIT[unit] ?? 1))
    }
    case 'Enum':
      return descriptor.allowedTokens?.[0]
    case 'OpenEnum':
    case 'Text':
      return 'Placeholder'
    case 'Color':
      return { red: 255, green: 180, blue: 80 }
    case 'TokenSet':
    case 'Channel':
      return undefined
  }
}

export const placeholderValues: Readonly<Record<string, DeviceValue>> = Object.fromEntries(
  [...catalogue, ...channelMembers].flatMap((descriptor) => {
    const value = HARMLESS[descriptor.key] ?? placeholderValue(descriptor)
    return value === undefined ? [] : [[descriptor.key, value] as const]
  }),
)

export const placeholderCapabilities: readonly DeviceCapability[] = catalogue.map(
  ({ key, kind, label, role, unit, min, max, step, allowedTokens }) => ({
    key,
    kind,
    label,
    controllable: role !== 'Reading' && role !== 'Diagnostic',
    isCritical: false,
    unit,
    min,
    max,
    step,
    allowedTokens,
    channels: kind === 'Channel' ? CHANNELS : undefined,
  }),
)
