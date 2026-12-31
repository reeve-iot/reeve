import { QueryClientProvider, QueryClient } from '@tanstack/react-query'
import { cleanup } from '@testing-library/react'
import { render } from '../../test/render'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import {
  canonicalCapabilityCatalog,
  type CanonicalCapabilityDescriptor,
  type CanonicalDeviceTypeKey,
} from '../../contracts/generated/canonicalDevices'
import {
  CapabilityKind,
  type CanonicalCapabilityStateValue,
  type CapabilityAvailability,
} from '../../contracts/capabilityAvailability'
import {
  formatCanonicalToken,
  formatCanonicalUnit,
  isMappedCanonicalUnit,
} from '../devices/controls/capabilityRendering'
import { isAlarmStateKey } from '../devices/detection'
import { formatLinkQualityPercent } from '../devices/controls/sensorCapabilityTreatments'
import { apiClient } from '../../lib/api'
import { DeviceTile } from './DeviceTile'

const DEVICE_ID = '22222222-2222-4222-8222-222222222222'
const SOURCE_ID = '0x00124b0099ff11ee'
const ROOM_ID = '33333333-3333-4333-8333-333333333333'

const RAW_TEXT_VALUE = 'fw-3.14.2-vendorblob'
const RAW_OPEN_ENUM_VALUE = 'vendor_effect_c0ffee'
const RAW_TOKEN_SET_VALUE = 'vendor_area_deadbe'
const RAW_TOKEN_SET_VALUE_2 = 'vendor_area_cafe01'

const RAW_LINK_QUALITY = 142

const BANNED_TECHNICAL_STRINGS = [
  DEVICE_ID,
  SOURCE_ID,
  ROOM_ID,
  'Salon',
  'reeve.zigbee2mqtt',
  'Zigbee2MQTT',
  'Fresh',
  'fresh',
  'Stale',
  'stale',
  'unknown',
  RAW_TEXT_VALUE,
  RAW_OPEN_ENUM_VALUE,
  RAW_TOKEN_SET_VALUE,
  RAW_TOKEN_SET_VALUE_2,
]

function buildSummary(
  deviceType: string,
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedDeviceSummary {
  const MINUTES_AGO = new Date(Date.now() - 3 * 60 * 1000).toISOString()
  return {
    id: DEVICE_ID,
    deviceType,
    sourceId: SOURCE_ID,
    friendlyName: 'Urządzenie testowe',
    roomId: ROOM_ID,
    roomName: 'Salon',
    availability: 'Online',
    capturedAtUtc: MINUTES_AGO,
    lastSeenAtUtc: MINUTES_AGO,
    freshness: 'Fresh',
    isControllable: false,
    effectiveAccess: {
      deviceId: DEVICE_ID,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    pluginTypeId: 'reeve.zigbee2mqtt',
    pluginDisplayName: 'Zigbee2MQTT',
    unmappedProperties: [],
    availabilityDescriptor: { deviceType, capabilities },
    canonicalState,
  } as unknown as TypedDeviceSummary
}

function reportedToken(capability: CanonicalCapabilityDescriptor): string | undefined {
  return isAlarmStateKey(capability.key) ? 'critical' : capability.allowedTokens?.[0]
}

function canonicalValuesFor(
  capability: CanonicalCapabilityDescriptor,
): Record<string, CanonicalCapabilityStateValue> | null {
  switch (capability.kind) {
    case CapabilityKind.Toggle:
      return { [capability.key]: { kind: CapabilityKind.Toggle, toggle: true } }
    case CapabilityKind.Number:
      return {
        [capability.key]: { kind: CapabilityKind.Number, number: numberValueFor(capability) },
      }
    case CapabilityKind.Enum:
      return {
        [capability.key]: {
          kind: CapabilityKind.Enum,
          text: reportedToken(capability) ?? 'placeholder_token',
        },
      }
    case CapabilityKind.Text:
      return { [capability.key]: { kind: CapabilityKind.Text, text: RAW_TEXT_VALUE } }
    case CapabilityKind.OpenEnum:
      return { [capability.key]: { kind: CapabilityKind.OpenEnum, text: RAW_OPEN_ENUM_VALUE } }
    case CapabilityKind.TokenSet:
      return {
        [capability.key]: {
          kind: CapabilityKind.TokenSet,
          tokens: [RAW_TOKEN_SET_VALUE, RAW_TOKEN_SET_VALUE_2],
        },
      }
    case CapabilityKind.Color:
      return {
        [capability.key]: {
          kind: CapabilityKind.Color,
          color: { red: 12, green: 34, blue: 56, model: 0 },
        },
      }
    case CapabilityKind.Channel:
      return {
        [`${capability.key}[1].isOn`]: { kind: CapabilityKind.Toggle, toggle: true },
        [`${capability.key}[2].isOn`]: { kind: CapabilityKind.Toggle, toggle: true },
      }
    default:
      return null
  }
}

function numberValueFor(capability: CanonicalCapabilityDescriptor): number {
  if (capability.key === 'sensor.linkQuality') return RAW_LINK_QUALITY
  const base = 21.5
  const min = capability.min ?? Number.NEGATIVE_INFINITY
  const max = capability.max ?? Number.POSITIVE_INFINITY
  return Math.min(Math.max(base, min), max)
}

function availabilityFor(
  capability: CanonicalCapabilityDescriptor,
  deviceType: CanonicalDeviceTypeKey,
): CapabilityAvailability | null {
  const base = {
    key: capability.key,
    label: capability.label,
    controllable:
      capability.kind === CapabilityKind.Channel &&
      deviceType !== 'SceneController' &&
      capability.key !== 'switch.channels',
    isCritical: false,
  }
  switch (capability.kind) {
    case CapabilityKind.Toggle:
    case CapabilityKind.Text:
    case CapabilityKind.Color:
      return { ...base, kind: capability.kind } as CapabilityAvailability
    case CapabilityKind.Number:
      return {
        ...base,
        kind: CapabilityKind.Number,
        unit: capability.unit ?? null,
        min: capability.min ?? null,
        max: capability.max ?? null,
        step: capability.step ?? null,
      } as CapabilityAvailability
    case CapabilityKind.Enum:
    case CapabilityKind.OpenEnum:
      return {
        ...base,
        kind: capability.kind,
        allowedTokens: capability.allowedTokens ?? null,
      } as CapabilityAvailability
    case CapabilityKind.TokenSet:
      return {
        ...base,
        kind: capability.kind,
        allowedTokens: capability.allowedTokens ?? [RAW_TOKEN_SET_VALUE, RAW_TOKEN_SET_VALUE_2],
      } as CapabilityAvailability
    case CapabilityKind.Channel:
      return {
        ...base,
        kind: CapabilityKind.Channel,
        channels: [
          { number: 1, sourceId: null, label: capability.label, controllable: base.controllable },
          { number: 2, sourceId: null, label: capability.label, controllable: base.controllable },
        ],
      } as CapabilityAvailability
    default:
      return null
  }
}

interface DerivedCapability {
  descriptorEntry: CapabilityAvailability
  state: Record<string, CanonicalCapabilityStateValue>
}

function deriveCapability(
  capability: CanonicalCapabilityDescriptor,
  deviceType: CanonicalDeviceTypeKey,
): DerivedCapability | null {
  const descriptorEntry = availabilityFor(capability, deviceType)
  const state = canonicalValuesFor(capability)
  if (descriptorEntry === null || state === null) return null
  return {
    descriptorEntry,
    state: deviceType === 'SceneController' && capability.kind === CapabilityKind.Channel
      ? {}
      : state,
  }
}

const DEVICE_TYPES = Object.keys(canonicalCapabilityCatalog) as CanonicalDeviceTypeKey[]

function catalogFor(deviceType: CanonicalDeviceTypeKey): readonly CanonicalCapabilityDescriptor[] {
  return canonicalCapabilityCatalog[deviceType] as readonly CanonicalCapabilityDescriptor[]
}

const CATALOG_ENTRIES = DEVICE_TYPES.flatMap((deviceType) =>
  catalogFor(deviceType).map((capability) => ({ deviceType, capability })),
)

const EXERCISED_KEYS = new Set(
  CATALOG_ENTRIES.filter(({ deviceType, capability }) => deriveCapability(capability, deviceType) !== null).map(
    ({ capability }) => capability.key,
  ),
)

function descriptorDeviceInOrder(
  deviceType: CanonicalDeviceTypeKey,
  order: readonly CanonicalCapabilityDescriptor[],
): TypedDeviceSummary {
  const capabilities: CapabilityAvailability[] = []
  const canonicalState: Record<string, CanonicalCapabilityStateValue> = {}
  for (const capability of order) {
    const derived = deriveCapability(capability, deviceType)
    if (derived === null) continue
    capabilities.push(derived.descriptorEntry)
    Object.assign(canonicalState, derived.state)
  }
  return buildSummary(deviceType, capabilities, canonicalState)
}

function fullDescriptorDevice(deviceType: CanonicalDeviceTypeKey): TypedDeviceSummary {
  return descriptorDeviceInOrder(deviceType, catalogFor(deviceType))
}

function singleCapabilityDevice(
  deviceType: CanonicalDeviceTypeKey,
  capability: CanonicalCapabilityDescriptor,
): TypedDeviceSummary | null {
  const derived = deriveCapability(capability, deviceType)
  if (derived === null) return null
  return buildSummary(deviceType, [derived.descriptorEntry], derived.state)
}

const STATE_ENUM_KEYS = new Set<string>([
  'climate.runningState',
  'climate.mode',
  'cover.state',
  'lock.lockState',
  'lock.doorState',
  'smokecodetector.alarmState',
  'gasdetector.alarmState',
  'valve.state',
  'vacuum.activity',
  'mediaplayer.state',
  'alarmcontrolpanel.state',
  'fan.fanMode',
  'appliance.operationalState',
  'airpurifier.airQuality',
  'evcharger.state',
  'airpurifier.fanMode',
])

const CONFIGURATION_ENUM_KEYS = new Set<string>([
  'fan.direction',
  'climate.fanMode',
  'switch.powerOnBehavior',
  'switch.childLock',
  'outlet.powerOnBehavior',
  'outlet.childLock',
  'climate.preset',
  'climate.childLock',
  'climate.awayMode',
  'climate.autoLock',
  'climate.windowDetection',
  'climate.week',
  'climate.swingMode',
  'climate.swingHorizontalMode',
  'cover.deviceClass',
  'smokecodetector.sensitivity',
  'gasdetector.sensitivity',
  'humidifier.deviceClass',
  'vacuum.command',
  'mediaplayer.command',
  'chime.command',
  'appliance.deviceClass',
  'appliance.command',
  'airpurifier.direction',
  'airpurifier.hepaFilterChange',
  'airpurifier.carbonFilterChange',
  'airpurifier.command',
  'camera.nightVision',
  'camera.nightVisionIllumination',
  'camera.twoWayTalk',
  'camera.statusLightBrightness',
  'camera.streamState',
])

function stateEnumsOf(
  deviceType: CanonicalDeviceTypeKey,
): readonly CanonicalCapabilityDescriptor[] {
  return catalogFor(deviceType).filter(
    (capability) =>
      capability.kind === CapabilityKind.Enum && STATE_ENUM_KEYS.has(capability.key),
  )
}

const EXPECTED_UNIT_SYMBOLS: Record<string, string> = {
  ampere: 'A',
  becquerel_per_cubic_meter: 'Bq/m³',
  celsius: '°C',
  count: '',
  currency_per_kilowatt_hour: '/kWh',
  cubic_meter_per_hour: 'm³/h',
  day: 'd',
  decibel: 'dB',
  degree: '°',
  fps: 'fps',
  hectopascal: 'hPa',
  index: '',
  kelvin: 'K',
  lqi: '',
  lux: 'lx',
  microgram_per_cubic_meter: 'µg/m³',
  minute: 'min',
  percent: '%',
  ppm: 'ppm',
  second: 's',
  volt: 'V',
  watt: 'W',
  watt_hour: 'Wh',
}

const CATALOG_UNIT_TOKENS = [
  ...new Set(
    CATALOG_ENTRIES.map(({ capability }) => capability.unit).filter(
      (unit): unit is string => unit != null && unit !== '',
    ),
  ),
].sort()

function technicalTokensFor(capabilities: readonly CanonicalCapabilityDescriptor[]): string[] {
  const tokens = new Set<string>()
  for (const capability of capabilities) {
    tokens.add(capability.key)
    const unit = capability.unit
    if (unit == null || unit === '') continue
    if (EXPECTED_UNIT_SYMBOLS[unit] !== unit) tokens.add(unit)
  }
  return [...tokens]
}

const CAPABILITY_NAMES = new RegExp(
  [...new Set(CATALOG_ENTRIES.map(({ capability }) => capability.label))]
    .sort((a, b) => b.length - a.length)
    .map((label) => label.replace(/[.*+?^${}()|[\]\\]/g, '\\$&'))
    .join('|'),
  'gi',
)

function withoutCapabilityNames(rendered: string): string {
  return rendered.replace(CAPABILITY_NAMES, ' ')
}

function expectNoTechnicalLeak(rendered: string, extraBanned: string[], context: string) {
  const named = withoutCapabilityNames(rendered)
  for (const banned of [...BANNED_TECHNICAL_STRINGS, ...extraBanned]) {
    if (banned === '') continue
    expect(named, `${context} leaked "${banned}"`).not.toContain(banned)
  }
}

function attributeValues(container: HTMLElement): string[] {
  const values: string[] = []
  for (const element of [container, ...container.querySelectorAll('*')]) {
    for (const attribute of Array.from(element.attributes)) values.push(attribute.value)
  }
  return values
}

function renderedSurface(container: HTMLElement): string {
  return [container.textContent ?? '', ...attributeValues(container)].join('\n')
}

function renderTile(device: TypedDeviceSummary) {
  return render(
    <QueryClientProvider
      client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}
    >
      <DeviceTile device={device} onOpen={vi.fn()} />
    </QueryClientProvider>,
  )
}

beforeEach(() => {
  vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
    favoriteDeviceIds: [],
    customProperties: {},
  })
})

afterEach(() => {
  cleanup()
})

describe('Basic-surface fixtures are derived from the canonical catalog (drift gate)', () => {
  it('values every capability the checked-in catalog declares', () => {
    const unexercised = CATALOG_ENTRIES.filter(
      ({ deviceType, capability }) => deriveCapability(capability, deviceType) === null,
    ).map(({ deviceType, capability }) => `${deviceType}:${capability.key} (${capability.kind})`)

    expect(unexercised).toEqual([])
    expect(EXERCISED_KEYS.size).toBeGreaterThan(0)
  })

  it('exercises every catalog key of every catalog device type', () => {
    for (const deviceType of DEVICE_TYPES) {
      const declared = catalogFor(deviceType)
      expect(declared.length, `${deviceType} declares no capabilities`).toBeGreaterThan(0)
      for (const capability of declared) {
        expect(
          EXERCISED_KEYS.has(capability.key),
          `${deviceType}:${capability.key} is not exercised`,
        ).toBe(true)
      }
    }
  })

  it('holds every full-descriptor invariant when the producer declares the SAME set REVERSED', () => {
    for (const deviceType of DEVICE_TYPES) {
      const catalogOrder = catalogFor(deviceType)
      const reversedOrder = [...catalogOrder].reverse()
      const device = descriptorDeviceInOrder(deviceType, reversedOrder)

      const declaredKeys = (device.availabilityDescriptor?.capabilities ?? []).map((c) => c.key)
      const forwardKeys = (
        fullDescriptorDevice(deviceType).availabilityDescriptor?.capabilities ?? []
      ).map((c) => c.key)
      expect(new Set(declaredKeys), `${deviceType} reversal changed the capability SET`).toEqual(
        new Set(forwardKeys),
      )
      if (forwardKeys.length > 1) {
        expect(declaredKeys, `${deviceType} reversal produced the same order`).not.toEqual(forwardKeys)
      }

      const { container, unmount } = renderTile(device)
      expectFullDescriptorInvariants(deviceType, container, 'reversed catalog order')
      unmount()
    }
  })
})

describe('every catalog unit token has a display symbol (unit drift gate)', () => {
  it('maps every unit token the catalog declares to an explicit symbol', () => {
    const unmapped = CATALOG_UNIT_TOKENS.filter((unit) => !isMappedCanonicalUnit(unit))

    expect(unmapped, 'catalog unit tokens with no entry in UNIT_SYMBOLS').toEqual([])
    expect(CATALOG_UNIT_TOKENS.length).toBeGreaterThan(0)
  })

  it('renders each catalog unit token as the symbol this file expects', () => {
    const undeclared = CATALOG_UNIT_TOKENS.filter((unit) => !(unit in EXPECTED_UNIT_SYMBOLS))
    expect(undeclared, 'catalog unit tokens missing from EXPECTED_UNIT_SYMBOLS').toEqual([])

    for (const unit of CATALOG_UNIT_TOKENS) {
      expect(formatCanonicalUnit(unit), `unit token "${unit}"`).toBe(EXPECTED_UNIT_SYMBOLS[unit])
    }
  })

  it('never expects a raw snake_case token to be its own display symbol', () => {
    const selfRendering = Object.entries(EXPECTED_UNIT_SYMBOLS)
      .filter(([unit, symbol]) => symbol === unit && unit.includes('_'))
      .map(([unit]) => unit)

    expect(selfRendering, 'snake_case tokens declared as their own symbol').toEqual([])
  })

  it('bans a catalog unit token from the tiles regardless of what the formatter returns', () => {
    const allCatalogCapabilities = CATALOG_ENTRIES.map(({ capability }) => capability)
    const banned = new Set(technicalTokensFor(allCatalogCapabilities))

    const missing = CATALOG_UNIT_TOKENS.filter(
      (unit) => EXPECTED_UNIT_SYMBOLS[unit] !== unit && !banned.has(unit),
    )
    expect(missing, 'catalog unit tokens absent from the leak-sweep ban list').toEqual([])

    const unknownUnit = 'newton_meter_per_second'
    expect(isMappedCanonicalUnit(unknownUnit)).toBe(false)
    expect(formatCanonicalUnit(unknownUnit)).toBe(unknownUnit)
    expect(
      technicalTokensFor([
        {
          key: 'sensor.torque',
          label: 'Torque',
          kind: CapabilityKind.Number,
          unit: unknownUnit,
        } as unknown as CanonicalCapabilityDescriptor,
      ]),
    ).toContain(unknownUnit)
  })
})

function expectFullDescriptorInvariants(
  deviceType: CanonicalDeviceTypeKey,
  container: HTMLElement,
  context: string,
) {
  const capabilities = catalogFor(deviceType)

  const rendered = renderedSurface(container)
  expectNoTechnicalLeak(rendered, technicalTokensFor(capabilities), `${deviceType} (${context})`)
  if (capabilities.some((c) => c.key.endsWith('.linkQuality'))) {
    expect(rendered, `${deviceType} (${context})`).not.toContain(String(RAW_LINK_QUALITY))
  }

  const summarisable =
    deviceType !== 'Coordinator' &&
    capabilities.some(
    (c) =>
      c.kind === CapabilityKind.Toggle ||
      c.kind === CapabilityKind.Number ||
      c.kind === CapabilityKind.Enum ||
      c.kind === CapabilityKind.Channel,
  )
  if (summarisable) {
    const state = container.querySelector('[data-testid="basic-device-state"]')?.textContent ?? ''
    expect(state, `${deviceType} state line (${context})`).not.toBe('')
    expect(state, `${deviceType} state line (${context})`).not.toBe('—')
    expect(state, `${deviceType} state line (${context})`).not.toBe('Unavailable')
  }

  const stateEnums = stateEnumsOf(deviceType)
  if (stateEnums.length > 0) {
    const state = container.querySelector('[data-testid="basic-device-state"]')?.textContent ?? ''
    const expectedTokens = stateEnums.map((capability) => {
      const reported = reportedToken(capability) ?? ''
      expect(reported, `${deviceType}:${capability.key} declares no tokens`).not.toBe('')
      return formatCanonicalToken(reported)
    })

    expect(
      expectedTokens.some((token) => token !== '' && state.includes(token)),
      `${deviceType} state line "${state}" (${context}) carries none of its state Enums ${stateEnums
        .map((c) => c.key)
        .join(', ')}`,
    ).toBe(true)
  }
}

describe('a full catalog descriptor renders no technical token', () => {
  it.each(DEVICE_TYPES)(
    '%s: the whole catalog capability set on one tile leaks nothing resident-facing',
    (deviceType) => {
      const { container } = renderTile(fullDescriptorDevice(deviceType))
      expectFullDescriptorInvariants(deviceType, container, 'full catalog')
    },
  )
})

describe('every catalog Enum is classified as state or configuration (drift gate)', () => {
  it('partitions each declared Enum key into exactly one of the two sets', () => {
    const declared = CATALOG_ENTRIES.filter(
      ({ capability }) => capability.kind === CapabilityKind.Enum,
    ).map(({ capability }) => capability.key)

    const unclassified = declared.filter(
      (key) => !STATE_ENUM_KEYS.has(key) && !CONFIGURATION_ENUM_KEYS.has(key),
    )
    const doubleClassified = declared.filter(
      (key) => STATE_ENUM_KEYS.has(key) && CONFIGURATION_ENUM_KEYS.has(key),
    )
    const stale = [...STATE_ENUM_KEYS, ...CONFIGURATION_ENUM_KEYS].filter(
      (key) => !declared.includes(key),
    )

    expect(unclassified, 'catalog Enums with no state/configuration classification').toEqual([])
    expect(doubleClassified, 'catalog Enums classified as both').toEqual([])
    expect(stale, 'classified keys the catalog no longer declares').toEqual([])
  })
})

describe('each catalog key ALONE renders no technical token', () => {
  it.each(DEVICE_TYPES)(
    '%s: every declared capability, rendered as the only capability the device has',
    (deviceType) => {
      for (const capability of catalogFor(deviceType)) {
        const device = singleCapabilityDevice(deviceType, capability)
        expect(device, `${deviceType}:${capability.key} has no fixture`).not.toBeNull()

        const { container, unmount } = renderTile(device as TypedDeviceSummary)
        const rendered = renderedSurface(container)
        expectNoTechnicalLeak(
          rendered,
          technicalTokensFor([capability]),
          `${deviceType}:${capability.key} (alone)`,
        )
        if (capability.kind === CapabilityKind.Text || capability.kind === CapabilityKind.OpenEnum) {
          const state = container.querySelector('[data-testid="basic-device-state"]')?.textContent ?? ''
          expect(state, `${deviceType}:${capability.key} state line`).toBe('Online')
        }
        if (CONFIGURATION_ENUM_KEYS.has(capability.key)) {
          const state = container.querySelector('[data-testid="basic-device-state"]')?.textContent ?? ''
          expect(state, `${deviceType}:${capability.key} state line`).toBe('Online')
        }
        if (STATE_ENUM_KEYS.has(capability.key)) {
          const state = container.querySelector('[data-testid="basic-device-state"]')?.textContent ?? ''
          expect(state, `${deviceType}:${capability.key} state line`).not.toBe('Online')
          expect(state, `${deviceType}:${capability.key} state line`).not.toBe('')
        }
        unmount()
      }
    },
  )
})

describe('the radio diagnostic is never a tile headline', () => {
  it('speaks neither the raw LQI nor a percentage when sensor.linkQuality is the only Number capability', () => {
    const capability = catalogFor('Sensor').find((c) => c.key === 'sensor.linkQuality')
    expect(capability, 'sensor.linkQuality is no longer in the catalog').toBeDefined()

    const device = singleCapabilityDevice('Sensor', capability as CanonicalCapabilityDescriptor)
    const { container } = renderTile(device as TypedDeviceSummary)

    const state = container.querySelector('[data-testid="basic-device-state"]')?.textContent ?? ''
    expect(state).toBe('Online')
    expect(state).not.toContain(String(RAW_LINK_QUALITY))
    expect(state).not.toContain(formatLinkQualityPercent(RAW_LINK_QUALITY))
    expect(renderedSurface(container)).not.toContain('sensor.linkQuality')
    expect(renderedSurface(container)).not.toContain('lqi')
  })
})

describe('the leak sweep covers ATTRIBUTES, not only displayed text', () => {
  it('sweeps every attribute value of a full catalog tile for the banned technical tokens', () => {
    for (const deviceType of DEVICE_TYPES) {
      const { container, unmount } = renderTile(fullDescriptorDevice(deviceType))
      const attributeSurface = attributeValues(container).join('\n')

      expect(attributeSurface.length, `${deviceType} rendered no attributes`).toBeGreaterThan(0)
      expectNoTechnicalLeak(
        attributeSurface,
        technicalTokensFor(catalogFor(deviceType)),
        `${deviceType} (attributes)`,
      )
      unmount()
    }
  })

  it('fails on a leak that lives ONLY in an attribute — which a textContent read would pass', () => {
    const { container } = renderTile(fullDescriptorDevice(DEVICE_TYPES[0]))
    const tile = container.querySelector('[data-testid="basic-device-tile"]')
    expect(tile, 'no tile rendered').not.toBeNull()

    ;(tile as HTMLElement).setAttribute('aria-label', `Urządzenie testowe (${SOURCE_ID})`)

    expect(container.textContent ?? '').not.toContain(SOURCE_ID)
    expect(renderedSurface(container)).toContain(SOURCE_ID)
    expect(() =>
      expectNoTechnicalLeak(renderedSurface(container), [], 'attribute-only probe'),
    ).toThrow(SOURCE_ID)
  })

  it('feeds the catalog sweeps a surface that INCLUDES the tile’s attribute values', () => {
    const { container } = renderTile(fullDescriptorDevice(DEVICE_TYPES[0]))
    const surface = renderedSurface(container)

    expect(surface).toContain('Urządzenie testowe')
    expect(container.querySelector('[data-testid="basic-device-tile"]')).toHaveAttribute(
      'data-unavailable',
      'false',
    )
    expect(attributeValues(container)).toContain('false')
    expect(container.textContent ?? '').not.toContain('false')
  })
})
