import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, screen } from '@testing-library/react'
import { render } from '../../test/render'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { CapabilityKind, type CanonicalCapabilityStateValue, type CapabilityAvailability } from '../../contracts/capabilityAvailability'
import { apiClient } from '../../lib/api'
import { DeviceTile } from './DeviceTile'

function tileDevice(
  deviceType: string,
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedDeviceSummary {
  return {
    id: '11111111-1111-4111-8111-111111111111',
    deviceType,
    sourceId: 'src',
    friendlyName: 'Device',
    roomId: null,
    roomName: null,
    availability: 'Online',
    capturedAtUtc: new Date().toISOString(),
    lastSeenAtUtc: new Date().toISOString(),
    freshness: 'Fresh',
    isControllable: true,
    effectiveAccess: {
      deviceId: '11111111-1111-4111-8111-111111111111',
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    unmappedProperties: [],
    availabilityDescriptor: { deviceType, capabilities },
    canonicalState,
  } as unknown as TypedDeviceSummary
}

const channels = (
  key: string,
  list: { number: number; label: string; controllable?: boolean; members?: { member: string; controllable: boolean }[] }[],
): CapabilityAvailability =>
  ({
    key,
    kind: CapabilityKind.Channel,
    controllable: true,
    label: 'Channels',
    isCritical: false,
    channels: list.map((channel) => ({ controllable: true, ...channel })),
  }) as CapabilityAvailability

const toggleCap = (key: string, label: string): CapabilityAvailability =>
  ({ key, kind: CapabilityKind.Toggle, controllable: true, label, isCritical: false }) as CapabilityAvailability

const num = (number: number): CanonicalCapabilityStateValue => ({ kind: CapabilityKind.Number, number })
const on = (toggle: boolean): CanonicalCapabilityStateValue => ({ kind: CapabilityKind.Toggle, toggle })

function renderTile(device: TypedDeviceSummary) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } })
  return render(
    <QueryClientProvider client={client}>
      <DeviceTile device={device} onOpen={vi.fn()} />
    </QueryClientProvider>,
  )
}

const stateLine = () => screen.getByTestId('basic-device-state').textContent?.replaceAll('\u00a0', ' ')

beforeEach(() => {
  vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({ favoriteDeviceIds: [], customProperties: {} } as never)
  vi.spyOn(apiClient.events, 'list').mockResolvedValue([])
})

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

describe('dimmable outlet tile', () => {
  const dimmable = [
    channels('outlet.channels', [{ number: 0, label: 'Lamp', members: [{ member: 'isOn', controllable: true }, { member: 'brightness', controllable: true }] }]),
  ]

  it('adds the level of a single dimmable plug to the state line', () => {
    renderTile(tileDevice('Outlet', dimmable, { 'outlet.channels[0].isOn': on(true), 'outlet.channels[0].brightness': num(60) }))

    expect(stateLine()).toBe('On · 60 %')
  })

  it('names no level for a strip, where one level would belong to one socket only', () => {
    const strip = [
      channels('outlet.channels', [
        { number: 0, label: 'A', members: [{ member: 'isOn', controllable: true }, { member: 'brightness', controllable: true }] },
        { number: 1, label: 'B' },
      ]),
    ]
    renderTile(
      tileDevice('Outlet', strip, {
        'outlet.channels[0].isOn': on(true),
        'outlet.channels[0].brightness': num(60),
        'outlet.channels[1].isOn': on(false),
      }),
    )

    expect(stateLine()).toBe('1 of 2 on')
  })
})

describe('appliance tile', () => {
  it('names each compartment with its current temperature', () => {
    const members = [{ member: 'targetTemperature', controllable: true }, { member: 'currentTemperature', controllable: false }]
    renderTile(
      tileDevice('Appliance', [channels('appliance.channels', [{ number: 1, label: 'Fridge', members }, { number: 2, label: 'Freezer', members }])], {
        'appliance.channels[1].currentTemperature': num(3.8),
        'appliance.channels[2].currentTemperature': num(-18.4),
      }),
    )

    expect(stateLine()).toContain('Fridge')
    expect(stateLine()).toContain('Freezer')
    expect(stateLine()).toContain('3.8')
  })

  it('counts the surfaces that are on after the appliance state', () => {
    const members = [{ member: 'isOn', controllable: false }]
    renderTile(
      tileDevice(
        'Appliance',
        [toggleCap('appliance.isOn', 'Power'), channels('appliance.channels', [0, 1, 2, 3].map((number) => ({ number, label: `Zone ${number}`, controllable: false, members })))],
        {
          'appliance.isOn': on(true),
          'appliance.channels[0].isOn': on(true),
          'appliance.channels[1].isOn': on(true),
          'appliance.channels[2].isOn': on(false),
          'appliance.channels[3].isOn': on(false),
        },
      ),
    )

    expect(stateLine()).toBe('On · 2 of 4 on')
  })
})

describe('water heater tile', () => {
  it('leads with Boost while a boost runs', () => {
    renderTile(
      tileDevice(
        'WaterHeater',
        [toggleCap('waterheater.isOn', 'Power'), toggleCap('waterheater.boost', 'Boost')],
        { 'waterheater.isOn': on(true), 'waterheater.boost': on(true) },
      ),
    )

    expect(stateLine()).toBe('Boost')
  })
})

describe('EV charger tile', () => {
  const caps = [
    { key: 'evcharger.state', kind: CapabilityKind.Enum, controllable: false, label: 'State', isCritical: false, allowedTokens: ['plugged_in_charging', 'not_plugged_in'] },
    toggleCap('evcharger.chargingEnabled', 'Charging enabled'),
    { key: 'evcharger.power', kind: CapabilityKind.Number, controllable: false, label: 'Power', isCritical: false, unit: 'watt' },
  ] as CapabilityAvailability[]

  it('leads with the charging state and the power, with the charging switch as the quick action', () => {
    renderTile(
      tileDevice('EvCharger', caps, {
        'evcharger.state': { kind: CapabilityKind.Enum, text: 'plugged_in_charging' },
        'evcharger.chargingEnabled': on(true),
        'evcharger.power': num(7200),
      }),
    )

    expect(stateLine()).toBe('Charging · 7,200 W')
    expect(screen.getByRole('switch')).toBeChecked()
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-on', 'true')
  })

  it('is not marked on while nothing is plugged in', () => {
    renderTile(
      tileDevice('EvCharger', caps, {
        'evcharger.state': { kind: CapabilityKind.Enum, text: 'not_plugged_in' },
        'evcharger.chargingEnabled': on(true),
      }),
    )

    expect(stateLine()).toBe('Not plugged in')
    expect(screen.getByTestId('basic-device-tile')).toHaveAttribute('data-on', 'false')
  })
})

describe('camera tile', () => {
  it('shows the last doorbell ring in place of the plain state', async () => {
    vi.spyOn(apiClient.events, 'list').mockResolvedValue([
      { id: 'e', deviceId: '11111111-1111-4111-8111-111111111111', eventType: 'camera.doorbellPressed', occurredAtUtc: new Date(Date.now() - 120_000).toISOString() },
    ] as never)
    renderTile(tileDevice('Camera', [], {}))

    expect(await screen.findByText(/Last ring · 2 min ago/)).toBeInTheDocument()
  })

  it('keeps the plain state for a camera that never rang', () => {
    renderTile(tileDevice('Camera', [], {}))

    expect(stateLine()).toBe('Online')
  })
})
