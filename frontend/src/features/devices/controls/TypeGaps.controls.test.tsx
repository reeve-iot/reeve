import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { EvChargerDeviceControl } from './EvChargerDeviceControl'
import { MediaPlayerDeviceControl } from './MediaPlayerDeviceControl'
import { WaterHeaterDeviceControl } from './WaterHeaterDeviceControl'
import type {
  TypedEvChargerDevice,
  TypedMediaPlayerDevice,
  TypedWaterHeaterDevice,
} from '../../../contracts/typedDeviceContracts'
import {
  CanonicalDeviceType,
  CapabilityKind,
  type CanonicalCapabilityStateValue,
  type CapabilityAvailability,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'
import { setupUser } from '../../../test/userEvent'

function wrapper({ children }: { children: React.ReactNode }) {
  const client = new QueryClient({ defaultOptions: { mutations: { retry: false } } })
  return <QueryClientProvider client={client}>{children}</QueryClientProvider>
}

function device<T>(
  deviceType: string,
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): T {
  return {
    id: 'device-1',
    deviceType,
    sourceId: 'src-1',
    friendlyName: 'Device',
    availability: 'Online',
    roomId: null,
    roomName: null,
    capturedAtUtc: '2026-12-15T10:00:00Z',
    lastSeenAtUtc: '2026-12-15T10:00:00Z',
    freshness: 'Fresh',
    isControllable: true,
    effectiveAccess: { deviceId: 'device-1', canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null },
    unmappedProperties: [],
    availabilityDescriptor: { deviceType, capabilities },
    canonicalState,
  } as unknown as T
}

const toggleCap = (key: string, label: string, controllable = true): CapabilityAvailability =>
  ({ key, kind: CapabilityKind.Toggle, controllable, label, isCritical: false }) as CapabilityAvailability
const numberCap = (key: string, label: string, unit: string, extra: Partial<CapabilityAvailability> = {}): CapabilityAvailability =>
  ({ key, kind: CapabilityKind.Number, controllable: false, label, isCritical: false, unit, ...extra }) as CapabilityAvailability
const num = (number: number): CanonicalCapabilityStateValue => ({ kind: CapabilityKind.Number, number })
const on = (toggle: boolean): CanonicalCapabilityStateValue => ({ kind: CapabilityKind.Toggle, toggle })

let send: ReturnType<typeof vi.spyOn>

beforeEach(() => {
  send = vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

describe('EvChargerDeviceControl', () => {
  const stateCap: CapabilityAvailability = {
    key: 'evcharger.state',
    kind: CapabilityKind.Enum,
    controllable: false,
    label: 'State',
    isCritical: false,
    allowedTokens: ['not_plugged_in', 'plugged_in_charging', 'fault'],
  }
  const full = [
    stateCap,
    toggleCap('evcharger.chargingEnabled', 'Charging enabled'),
    numberCap('evcharger.maximumChargeCurrent', 'Maximum charge current', 'ampere', { controllable: true, min: 6, max: 32, step: 1 }),
    numberCap('evcharger.power', 'Power', 'watt'),
    numberCap('evcharger.sessionEnergy', 'Session energy', 'watt_hour'),
    numberCap('evcharger.sessionDuration', 'Session duration', 'second'),
    numberCap('evcharger.stateOfCharge', 'State of charge', 'percent'),
    { key: 'evcharger.fault', kind: CapabilityKind.Text, controllable: false, label: 'Fault', isCritical: false } as CapabilityAvailability,
  ]
  const charging = {
    'evcharger.state': { kind: CapabilityKind.Enum, text: 'plugged_in_charging' } as CanonicalCapabilityStateValue,
    'evcharger.chargingEnabled': on(true),
    'evcharger.maximumChargeCurrent': num(16),
    'evcharger.power': num(7200),
    'evcharger.sessionEnergy': num(12400),
    'evcharger.sessionDuration': num(6180),
    'evcharger.stateOfCharge': num(64),
  }

  it('headlines the state and the power and shows each declared session readout', () => {
    render(<EvChargerDeviceControl device={device<TypedEvChargerDevice>('EvCharger', full, charging)} canControl />, { wrapper })

    expect(screen.getByTestId('ev-charger-state')).toHaveTextContent('Charging · 7,200 W')
    expect(screen.getByTestId('metric-session-energy')).toHaveTextContent('12.4 kWh')
    expect(screen.getByTestId('metric-session-duration')).toHaveTextContent('1 h 43 min')
    expect(screen.getByTestId('metric-state-of-charge')).toHaveTextContent('64')
  })

  it('shows nothing for a member the charger does not declare', () => {
    const minimal = [stateCap, toggleCap('evcharger.chargingEnabled', 'Charging enabled')]
    render(
      <EvChargerDeviceControl
        device={device<TypedEvChargerDevice>('EvCharger', minimal, { 'evcharger.state': charging['evcharger.state'], 'evcharger.chargingEnabled': on(false) })}
        canControl
      />,
      { wrapper },
    )

    expect(screen.queryByRole('slider')).toBeNull()
    expect(screen.queryByTestId('metric-state-of-charge')).toBeNull()
    expect(screen.queryByTestId('metric-session-energy')).toBeNull()
    expect(screen.queryByTestId('ev-charger-fault')).toBeNull()
  })

  it('switches charging with the charging-enabled key', async () => {
    const user = setupUser()
    render(<EvChargerDeviceControl device={device<TypedEvChargerDevice>('EvCharger', full, charging)} canControl />, { wrapper })

    await user.click(screen.getByRole('switch', { name: 'Charging enabled' }))

    await waitFor(() => {
      expect(send).toHaveBeenCalledWith('device-1', {
        deviceType: CanonicalDeviceType.EvCharger,
        values: [{ key: 'evcharger.chargingEnabled', kind: CapabilityKind.Toggle, boolValue: false }],
      })
    })
  })

  it('keeps the maximum current slider inside the declared range and sends the value in amperes', async () => {
    render(<EvChargerDeviceControl device={device<TypedEvChargerDevice>('EvCharger', full, charging)} canControl />, { wrapper })
    const slider = screen.getByRole('slider', { name: 'Maximum charge current' })

    expect(slider).toHaveAttribute('aria-valuemin', '6')
    expect(slider).toHaveAttribute('aria-valuemax', '32')
    fireEvent.keyDown(slider, { key: 'ArrowRight' })

    await waitFor(() => {
      expect(send).toHaveBeenCalledWith('device-1', {
        deviceType: CanonicalDeviceType.EvCharger,
        values: [{ key: 'evcharger.maximumChargeCurrent', kind: CapabilityKind.Number, numberValue: 17 }],
      })
    })
  })

  it('takes the upper bound of the current slider from the circuit capacity when the range declares none', () => {
    const open = full.map((cap) => (cap.key === 'evcharger.maximumChargeCurrent' ? { ...cap, max: undefined } : cap)) as CapabilityAvailability[]
    const withCapacity = [...open, numberCap('evcharger.circuitCapacity', 'Circuit capacity', 'ampere')]
    render(
      <EvChargerDeviceControl
        device={device<TypedEvChargerDevice>('EvCharger', withCapacity, { ...charging, 'evcharger.circuitCapacity': num(25) })}
        canControl
      />,
      { wrapper },
    )

    expect(screen.getByRole('slider', { name: 'Maximum charge current' })).toHaveAttribute('aria-valuemax', '25')
  })

  it('shows the fault the charger reports as an alert and leaves the switch usable', () => {
    render(
      <EvChargerDeviceControl
        device={device<TypedEvChargerDevice>('EvCharger', full, {
          ...charging,
          'evcharger.state': { kind: CapabilityKind.Enum, text: 'fault' },
          'evcharger.fault': { kind: CapabilityKind.Text, text: 'Ground fault' },
        })}
        canControl
      />,
      { wrapper },
    )

    expect(screen.getByTestId('ev-charger-fault')).toHaveTextContent('Ground fault')
    expect(screen.getByRole('switch', { name: 'Charging enabled' })).toBeEnabled()
  })

  it('disables the switch and the slider without control rights', () => {
    render(<EvChargerDeviceControl device={device<TypedEvChargerDevice>('EvCharger', full, charging)} />, { wrapper })

    expect(screen.getByRole('switch', { name: 'Charging enabled' })).toBeDisabled()
    expect(screen.getByRole('slider', { name: 'Maximum charge current' })).toBeDisabled()
  })
})

describe('WaterHeaterDeviceControl boost', () => {
  const boost = toggleCap('waterheater.boost', 'Boost')
  const duration = numberCap('waterheater.boostDuration', 'Boost duration', 'second', { controllable: true, min: 60, max: 86400, step: 60 })

  it('offers boost only when the heater also declares a duration', () => {
    render(
      <WaterHeaterDeviceControl
        device={device<TypedWaterHeaterDevice>('WaterHeater', [boost], { 'waterheater.boost': on(false) })}
        canControl
      />,
      { wrapper },
    )

    expect(screen.queryByTestId('waterheater-boost-switch')).toBeNull()
  })

  it('turns boost on together with the shown duration', async () => {
    const user = setupUser()
    render(
      <WaterHeaterDeviceControl
        device={device<TypedWaterHeaterDevice>('WaterHeater', [boost, duration], {
          'waterheater.boost': on(false),
          'waterheater.boostDuration': num(3600),
        })}
        canControl
      />,
      { wrapper },
    )

    await user.click(screen.getByTestId('waterheater-boost-switch'))

    await waitFor(() => {
      expect(send).toHaveBeenCalledWith('device-1', {
        deviceType: CanonicalDeviceType.WaterHeater,
        values: [
          { key: 'waterheater.boostDuration', kind: CapabilityKind.Number, numberValue: 3600 },
          { key: 'waterheater.boost', kind: CapabilityKind.Toggle, boolValue: true },
        ],
      })
    })
  })

  it('falls back to the shortest declared duration when none has been reported', async () => {
    const user = setupUser()
    render(
      <WaterHeaterDeviceControl
        device={device<TypedWaterHeaterDevice>('WaterHeater', [boost, duration], { 'waterheater.boost': on(false) })}
        canControl
      />,
      { wrapper },
    )

    await user.click(screen.getByTestId('waterheater-boost-switch'))

    await waitFor(() => {
      expect(send.mock.calls[0][1].values[0]).toEqual({ key: 'waterheater.boostDuration', kind: CapabilityKind.Number, numberValue: 60 })
    })
  })

  it('carries the duration with boost-on even when the duration cannot be set', async () => {
    const user = setupUser()
    const fixed = { ...duration, controllable: false } as CapabilityAvailability
    render(
      <WaterHeaterDeviceControl
        device={device<TypedWaterHeaterDevice>('WaterHeater', [boost, fixed], {
          'waterheater.boost': on(false),
          'waterheater.boostDuration': num(1800),
        })}
        canControl
      />,
      { wrapper },
    )

    await user.click(screen.getByTestId('waterheater-boost-switch'))

    await waitFor(() => {
      expect(send.mock.calls[0][1].values).toEqual([
        { key: 'waterheater.boostDuration', kind: CapabilityKind.Number, numberValue: 1800 },
        { key: 'waterheater.boost', kind: CapabilityKind.Toggle, boolValue: true },
      ])
    })
  })

  it('cancels boost without sending a duration', async () => {
    const user = setupUser()
    render(
      <WaterHeaterDeviceControl
        device={device<TypedWaterHeaterDevice>('WaterHeater', [boost, duration], {
          'waterheater.boost': on(true),
          'waterheater.boostDuration': num(3600),
        })}
        canControl
      />,
      { wrapper },
    )

    await user.click(screen.getByTestId('waterheater-boost-switch'))

    await waitFor(() => {
      expect(send).toHaveBeenCalledWith('device-1', {
        deviceType: CanonicalDeviceType.WaterHeater,
        values: [{ key: 'waterheater.boost', kind: CapabilityKind.Toggle, boolValue: false }],
      })
    })
  })

  it('sends the duration on the duration key within the declared range', async () => {
    render(
      <WaterHeaterDeviceControl
        device={device<TypedWaterHeaterDevice>('WaterHeater', [boost, duration], {
          'waterheater.boost': on(false),
          'waterheater.boostDuration': num(3600),
        })}
        canControl
      />,
      { wrapper },
    )
    const slider = screen.getByRole('slider', { name: 'Boost duration' })

    expect(slider).toHaveAttribute('aria-valuemin', '60')
    expect(slider).toHaveAttribute('aria-valuemax', '86400')
    fireEvent.keyDown(slider, { key: 'ArrowRight' })

    await waitFor(() => {
      expect(send).toHaveBeenCalledWith('device-1', {
        deviceType: CanonicalDeviceType.WaterHeater,
        values: [{ key: 'waterheater.boostDuration', kind: CapabilityKind.Number, numberValue: 3660 }],
      })
    })
  })
})

describe('MediaPlayerDeviceControl power', () => {
  it('shows a power switch only when the player declares mediaplayer.isOn and sends it', async () => {
    const user = setupUser()
    render(
      <MediaPlayerDeviceControl
        device={device<TypedMediaPlayerDevice>('MediaPlayer', [toggleCap('mediaplayer.isOn', 'Is on')], { 'mediaplayer.isOn': on(false) })}
        canControl
      />,
      { wrapper },
    )

    await user.click(screen.getByTestId('mediaplayer-power-switch'))

    await waitFor(() => {
      expect(send).toHaveBeenCalledWith('device-1', {
        deviceType: CanonicalDeviceType.MediaPlayer,
        values: [{ key: 'mediaplayer.isOn', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('shows no power switch for a player that does not declare it', () => {
    render(<MediaPlayerDeviceControl device={device<TypedMediaPlayerDevice>('MediaPlayer', [], {})} canControl />, { wrapper })

    expect(screen.queryByTestId('mediaplayer-power-switch')).toBeNull()
  })
})
