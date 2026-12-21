import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { PlugDeviceControl } from './PlugDeviceControl'
import { ApplianceDeviceControl } from './ApplianceDeviceControl'
import type { TypedApplianceDevice, TypedOutletDevice } from '../../../contracts/typedDeviceContracts'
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

const base = {
  sourceId: 'src-1',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-12-15T10:00:00Z',
  lastSeenAtUtc: '2026-12-15T10:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  unmappedProperties: [],
}

function access(id: string) {
  return { deviceId: id, canView: true, canControl: true, resolutionSource: 'RolePermissions', overrideMode: null }
}

function outlet(
  channels: NonNullable<Extract<CapabilityAvailability, { kind: 'Channel' }>['channels']>,
  state: Record<string, CanonicalCapabilityStateValue | null>,
): TypedOutletDevice {
  return {
    ...base,
    id: 'strip',
    deviceType: 'Outlet',
    friendlyName: 'Strip',
    effectiveAccess: access('strip'),
    availabilityDescriptor: {
      deviceType: 'Outlet',
      capabilities: [{ key: 'outlet.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels', isCritical: false, channels }],
    },
    canonicalState: state,
  } as unknown as TypedOutletDevice
}

function appliance(
  deviceClass: string,
  channels: NonNullable<Extract<CapabilityAvailability, { kind: 'Channel' }>['channels']>,
  state: Record<string, CanonicalCapabilityStateValue | null>,
): TypedApplianceDevice {
  return {
    ...base,
    id: 'kitchen',
    deviceType: 'Appliance',
    friendlyName: 'Kitchen',
    effectiveAccess: access('kitchen'),
    availabilityDescriptor: {
      deviceType: 'Appliance',
      capabilities: [
        { key: 'appliance.deviceClass', kind: CapabilityKind.Enum, controllable: false, label: 'Device class', isCritical: false, allowedTokens: [deviceClass] },
        { key: 'appliance.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels', isCritical: false, channels },
      ],
    },
    canonicalState: { 'appliance.deviceClass': { kind: CapabilityKind.Enum, text: deviceClass }, ...state },
  } as unknown as TypedApplianceDevice
}

const num = (number: number): CanonicalCapabilityStateValue => ({ kind: CapabilityKind.Number, number })
const on = (toggle: boolean): CanonicalCapabilityStateValue => ({ kind: CapabilityKind.Toggle, toggle })

let send: ReturnType<typeof vi.spyOn>

beforeEach(() => {
  send = vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

describe('outlet channel brightness', () => {
  const dimmable = [
    { number: 0, label: 'Floor lamp', controllable: true, members: [{ member: 'isOn', controllable: true }, { member: 'brightness', controllable: true, min: 1, max: 100 }] },
    { number: 1, label: 'Reading lamp', controllable: true },
  ]
  const state = { 'outlet.channels[0].isOn': on(true), 'outlet.channels[0].brightness': num(60), 'outlet.channels[1].isOn': on(false) }

  it('draws a slider under the channel that declares brightness and none under a channel that does not', () => {
    render(<PlugDeviceControl device={outlet(dimmable, state)} canControl />, { wrapper })

    expect(within(screen.getByTestId('channel-members-0')).getByRole('slider', { name: 'Floor lamp · Brightness' })).toBeInTheDocument()
    expect(screen.queryByTestId('channel-members-1')).toBeNull()
    expect(screen.getAllByRole('slider')).toHaveLength(1)
  })

  it('sends the level on the key of the channel whose slider moved, within the declared range', async () => {
    render(<PlugDeviceControl device={outlet(dimmable, state)} canControl />, { wrapper })

    fireEvent.keyDown(screen.getByRole('slider', { name: 'Floor lamp · Brightness' }), { key: 'ArrowRight' })

    await waitFor(() => {
      expect(send).toHaveBeenCalledWith('strip', {
        deviceType: CanonicalDeviceType.Outlet,
        values: [{ key: 'outlet.channels[0].brightness', kind: CapabilityKind.Number, numberValue: 61 }],
      })
    })
    expect(screen.getByRole('slider', { name: 'Floor lamp · Brightness' })).toHaveAttribute('aria-valuemin', '1')
  })

  it('leaves the slider disabled when the channel declares brightness as not controllable', () => {
    const readOnly = [{ number: 0, label: 'Lamp', controllable: true, members: [{ member: 'isOn', controllable: true }, { member: 'brightness', controllable: false }] }]
    render(<PlugDeviceControl device={outlet(readOnly, state)} canControl />, { wrapper })

    expect(screen.queryByRole('slider')).toBeNull()
    expect(screen.getByTestId('capability-outlet.channels[0].brightness-value')).toHaveTextContent('60')
  })
})

describe('appliance channels', () => {
  const fridge = [
    {
      number: 1,
      label: 'Fridge',
      controllable: true,
      members: [
        { member: 'targetTemperature', controllable: true, min: 2, max: 8, step: 0.5 },
        { member: 'currentTemperature', controllable: false },
      ],
    },
    {
      number: 2,
      label: 'Freezer',
      controllable: true,
      members: [
        { member: 'targetTemperature', controllable: true, min: -24, max: -16, step: 1 },
        { member: 'currentTemperature', controllable: false },
      ],
    },
  ]
  const fridgeState = {
    'appliance.channels[1].targetTemperature': num(4),
    'appliance.channels[1].currentTemperature': num(3.8),
    'appliance.channels[2].targetTemperature': num(-18),
    'appliance.channels[2].currentTemperature': num(-18.4),
  }

  it('shows one section per compartment with its own label, current reading and range', () => {
    render(<ApplianceDeviceControl device={appliance('refrigerator', fridge, fridgeState)} canControl />, { wrapper })

    expect(screen.getByRole('region', { name: 'Compartments' })).toBeInTheDocument()
    expect(within(screen.getByTestId('appliance-channel-1')).getByText('Fridge')).toBeInTheDocument()
    expect(screen.getByTestId('appliance-channel-1-current')).toHaveTextContent('Now 3.8 °C')
    expect(screen.getByTestId('appliance-channel-2-current')).toHaveTextContent('Now -18.4 °C')
    const freezerSlider = within(screen.getByTestId('appliance-channel-2')).getByRole('slider')
    expect(freezerSlider).toHaveAttribute('aria-valuemin', '-24')
    expect(freezerSlider).toHaveAttribute('aria-valuemax', '-16')
  })

  it('sends the target of the compartment whose slider moved', async () => {
    render(<ApplianceDeviceControl device={appliance('refrigerator', fridge, fridgeState)} canControl />, { wrapper })

    fireEvent.keyDown(within(screen.getByTestId('appliance-channel-1')).getByRole('slider'), { key: 'ArrowRight' })

    await waitFor(() => {
      expect(send).toHaveBeenCalledWith('kitchen', {
        deviceType: CanonicalDeviceType.Appliance,
        values: [{ key: 'appliance.channels[1].targetTemperature', kind: CapabilityKind.Number, numberValue: 4.5 }],
      })
    })
  })

  const cooktop = [
    {
      number: 0,
      label: 'Front left',
      controllable: false,
      members: [
        { member: 'temperatureLevel', controllable: true, allowedTokens: ['Low', 'Medium', 'High'] },
        { member: 'isOn', controllable: false },
      ],
    },
    { number: 1, label: 'Front right', controllable: false, members: [{ member: 'temperatureLevel', controllable: true, allowedTokens: ['Low', 'Medium', 'High'] }] },
  ]
  const cooktopState = {
    'appliance.channels[0].temperatureLevel': { kind: CapabilityKind.OpenEnum, text: 'Medium' } as CanonicalCapabilityStateValue,
    'appliance.channels[0].isOn': on(true),
  }

  it('offers the declared temperature levels as chips and sends the one chosen on that surface', async () => {
    const user = setupUser()
    render(<ApplianceDeviceControl device={appliance('cooktop', cooktop, cooktopState)} canControl />, { wrapper })

    expect(screen.getByRole('region', { name: 'Cook surfaces' })).toBeInTheDocument()
    await user.click(within(screen.getByTestId('appliance-channel-0')).getByRole('button', { name: 'High' }))

    await waitFor(() => {
      expect(send).toHaveBeenCalledWith('kitchen', {
        deviceType: CanonicalDeviceType.Appliance,
        values: [{ key: 'appliance.channels[0].temperatureLevel', kind: CapabilityKind.OpenEnum, textValue: 'High' }],
      })
    })
  })

  it('shows on/off only on the surfaces that declare it, and read-only when it is not controllable', () => {
    render(<ApplianceDeviceControl device={appliance('cooktop', cooktop, cooktopState)} canControl />, { wrapper })

    expect(screen.getByTestId('capability-appliance.channels[0].isOn-value')).toHaveTextContent('On')
    expect(within(screen.getByTestId('appliance-channel-1')).queryByText('Power')).toBeNull()
    expect(screen.queryByRole('switch')).toBeNull()
  })
})
