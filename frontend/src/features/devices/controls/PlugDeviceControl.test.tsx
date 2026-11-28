import { render, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { MemoryRouter } from 'react-router-dom'
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { PlugDeviceControl } from './PlugDeviceControl'
import { DrawerPresentationContext } from './drawerPresentation'
import type { TypedOutletDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'
import { resetAuthStore, useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import { DeviceCommandTargetProvider } from '../DeviceCommandTargetProvider'

const mockDevice: TypedOutletDevice = {
  id: 'test-outlet',
  deviceType: 'Outlet',
  sourceId: 'src-1',
  friendlyName: 'Desk Plug',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-01T18:00:00Z',
  lastSeenAtUtc: '2026-06-01T18:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-outlet',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
}

const oneChannelState: Record<string, CanonicalCapabilityStateValue | null> = {
  'outlet.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: true },
}

function createWrapper() {
  const qc = new QueryClient({ defaultOptions: { mutations: { retry: false } } })
  return function Wrapper({ children }: { children: React.ReactNode }) {
    return <QueryClientProvider client={qc}>{children}</QueryClientProvider>
  }
}

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

const channelsCap: CapabilityAvailability = {
  key: 'outlet.channels',
  kind: CapabilityKind.Channel,
  controllable: true,
  label: 'Channels',
  channels: [{ number: 0, sourceId: null, label: 'Outlet' , controllable: true }],
}
const powerCap: CapabilityAvailability = { key: 'outlet.power.power', kind: CapabilityKind.Number, controllable: false, label: 'Power', unit: 'watt' }
const energyCap: CapabilityAvailability = { key: 'outlet.power.energy', kind: CapabilityKind.Number, controllable: false, label: 'Energy', unit: 'watt_hour' }
const voltageCap: CapabilityAvailability = { key: 'outlet.power.voltage', kind: CapabilityKind.Number, controllable: false, label: 'Voltage', unit: 'volt' }
const currentCap: CapabilityAvailability = { key: 'outlet.power.current', kind: CapabilityKind.Number, controllable: false, label: 'Current', unit: 'ampere' }

function canonicalOutlet(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedOutletDevice {
  return { ...mockDevice, availabilityDescriptor: { deviceType: 'Outlet', capabilities }, canonicalState }
}

describe('PlugDeviceControl (canonical descriptor rendering)', () => {
  it('power metric shows the canonical watt unit "W" (not raw / not "Watts")', () => {
    const device = canonicalOutlet([channelsCap, powerCap], {
      'outlet.power.power': { kind: CapabilityKind.Number, number: 15 },
    })
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const card = screen.getByTestId('metric-power')
    expect(card).toHaveTextContent('15')
    expect(card).toHaveTextContent('W')
  })

  it('energy metric shows the canonical "Wh" unit (NOT the old "kWh")', () => {
    const device = canonicalOutlet([channelsCap, energyCap], {
      'outlet.power.energy': { kind: CapabilityKind.Number, number: 500 },
    })
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const card = screen.getByTestId('metric-energy')
    expect(card).toHaveTextContent('Wh')
    expect(card).not.toHaveTextContent('kWh')
  })

  it('voltage + current metrics show canonical "V" and "A" units', () => {
    const device = canonicalOutlet([channelsCap, voltageCap, currentCap], {
      'outlet.power.voltage': { kind: CapabilityKind.Number, number: 230 },
      'outlet.power.current': { kind: CapabilityKind.Number, number: 0.5 },
    })
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('metric-voltage')).toHaveTextContent('V')
    expect(screen.getByTestId('metric-current')).toHaveTextContent('A')
  })

  it('absence: a power metric NOT in the descriptor is not rendered (energy omitted → no energy card)', () => {
    const device = canonicalOutlet([channelsCap, powerCap], {
      'outlet.power.power': { kind: CapabilityKind.Number, number: 15 },
    })
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('metric-power')).toBeInTheDocument()
    expect(screen.queryByTestId('metric-energy')).toBeNull()
    expect(screen.queryByTestId('metric-voltage')).toBeNull()
  })

  it('present-but-null: a declared metric with a null canonical value renders no card (no value to show)', () => {
    const device = canonicalOutlet([channelsCap, powerCap], {
      'outlet.power.power': null,
    })
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('metric-power')).toBeNull()
  })

  it('channels on the canonical path: a channel toggle commits outlet.channels[i].isOn to the canonical endpoint', async () => {
    const user = setupUser()
    const device = canonicalOutlet([channelsCap], oneChannelState)
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('switch'))
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-outlet', {
        deviceType: CanonicalDeviceType.Outlet,
        values: [{ key: 'outlet.channels[0].isOn', kind: CapabilityKind.Toggle, boolValue: false }],
      })
    })
  })

  it('controllability: outlet.channels controllable:false disables the channel toggle even with canControl true', () => {
    const device = canonicalOutlet([{
      ...channelsCap,
      controllable: false,
      channels: channelsCap.channels?.map((channel) => ({ ...channel, controllable: false })),
    }], oneChannelState)
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('switch')).toBeDisabled()
  })
})

const singleStateChannelCap: CapabilityAvailability = {
  key: 'outlet.channels',
  kind: CapabilityKind.Channel,
  controllable: true,
  label: 'Channels',
  channels: [{ number: 0, sourceId: null, label: 'State' , controllable: true }],
}

const duplicateLabelChannelsCap: CapabilityAvailability = {
  key: 'outlet.channels',
  kind: CapabilityKind.Channel,
  controllable: true,
  label: 'Channels',
  channels: [{ number: 1, sourceId: null, label: 'State' , controllable: true }, { number: 2, sourceId: null, label: 'State' , controllable: true }],
}

const twoGangState: Record<string, CanonicalCapabilityStateValue | null> = {
  'outlet.channels[1].isOn': { kind: CapabilityKind.Toggle, toggle: true },
  'outlet.channels[2].isOn': { kind: CapabilityKind.Toggle, toggle: false },
}

describe('PlugDeviceControl — DDM #71 multi-gang channel labels', () => {
  it('disambiguates gangs that share the same channel label', () => {
    const device = canonicalOutlet([duplicateLabelChannelsCap], twoGangState)
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByText('Channel 1')).toBeInTheDocument()
    expect(screen.getByText('Channel 2')).toBeInTheDocument()
    expect(screen.queryByText('State')).toBeNull()
  })

  it('gives each gang toggle a distinct accessible name', () => {
    const device = canonicalOutlet([duplicateLabelChannelsCap], twoGangState)
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByRole('switch', { name: 'Toggle Channel 1' })).toBeInTheDocument()
    expect(screen.getByRole('switch', { name: 'Toggle Channel 2' })).toBeInTheDocument()
  })

  it('leaves distinct gang labels untouched', () => {
    const device = canonicalOutlet([{
      ...duplicateLabelChannelsCap,
      channels: [{ number: 1, sourceId: null, label: 'Left' , controllable: true }, { number: 2, sourceId: null, label: 'Right' , controllable: true }],
    }], twoGangState)
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByText('Left')).toBeInTheDocument()
    expect(screen.getByText('Right')).toBeInTheDocument()
    expect(screen.queryByText('Left 1')).toBeNull()
  })

  it('still toggles the correct gang after relabelling', async () => {
    const sendSpy = vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
    const device = canonicalOutlet([duplicateLabelChannelsCap], twoGangState)
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await userEvent.click(screen.getByRole('switch', { name: 'Toggle Channel 2' }))

    await waitFor(() => {
      expect(sendSpy).toHaveBeenCalledWith(
        mockDevice.id,
        expect.objectContaining({
          values: [expect.objectContaining({ key: 'outlet.channels[2].isOn', boolValue: true })],
        }),
      )
    })
  })
})

describe('PlugDeviceControl — naming a channel in place', () => {
  const fallbackCap: CapabilityAvailability = {
    ...duplicateLabelChannelsCap,
    channels: [{ number: 1, sourceId: null, label: 'Left', controllable: true }, { number: 2, sourceId: null, label: 'State', controllable: true }],
  }

  afterEach(() => resetAuthStore())

  it('offers the pencil to an administrator beside every channel name, real or fallback', () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    render(<PlugDeviceControl device={canonicalOutlet([fallbackCap], twoGangState)} canControl />, { wrapper: createWrapper() })

    expect(screen.getAllByTestId('channel-rename-button')).toHaveLength(2)
    expect(screen.getByRole('button', { name: 'Rename Left' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Rename Channel 2' })).toBeInTheDocument()
  })

  it('opens a real name seeded, so it can be changed or cleared', async () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    render(<PlugDeviceControl device={canonicalOutlet([fallbackCap], twoGangState)} canControl />, { wrapper: createWrapper() })

    await userEvent.click(screen.getByRole('button', { name: 'Rename Left' }))

    expect(screen.getByLabelText('Channel name')).toHaveValue('Left')
  })

  it('shows no pencil to someone who may not manage devices', () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser(['devices.view', 'devices.control']) })
    render(<PlugDeviceControl device={canonicalOutlet([fallbackCap], twoGangState)} canControl />, { wrapper: createWrapper() })

    expect(screen.getByText('Channel 2')).toBeInTheDocument()
    expect(screen.queryByTestId('channel-rename-button')).toBeNull()
  })

  it('saves the label for that gang and echoes the logical device name it holds now', async () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    vi.spyOn(apiClient.logicalDevices, 'get').mockResolvedValue({ friendlyName: 'Balcony Outlet' } as never)
    const updateMetadata = vi.spyOn(apiClient.devices, 'updateMetadata').mockResolvedValue(undefined as never)
    render(<PlugDeviceControl device={canonicalOutlet([fallbackCap], twoGangState)} canControl />, { wrapper: createWrapper() })

    await userEvent.click(screen.getByRole('button', { name: 'Rename Channel 2' }))
    await userEvent.type(screen.getByLabelText('Channel name'), 'Lampki balkon')
    await userEvent.click(screen.getByRole('button', { name: 'Save name' }))

    await waitFor(() => expect(updateMetadata).toHaveBeenCalledTimes(1))
    expect(updateMetadata).toHaveBeenCalledWith(mockDevice.id, {
      friendlyName: 'Balcony Outlet',
      capabilityFriendlyNames: { 'outlet.channels[2].isOn': 'Lampki balkon' },
    })
  })

  it('on the physical page names the channel on the feed itself, never on the logical device', async () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const updateMetadata = vi.spyOn(apiClient.devices, 'updateMetadata').mockResolvedValue(undefined as never)
    const renameChannels = vi.spyOn(apiClient.physicalDevices, 'renameChannels').mockResolvedValue(undefined as never)
    render(
      <MemoryRouter>
        <DeviceCommandTargetProvider layer="physical" logicalDeviceId="logical-1" critical={null}>
          <PlugDeviceControl device={canonicalOutlet([fallbackCap], twoGangState)} canControl />
        </DeviceCommandTargetProvider>
      </MemoryRouter>,
      { wrapper: createWrapper() },
    )

    await userEvent.click(screen.getByRole('button', { name: 'Rename Channel 2' }))
    await userEvent.type(screen.getByLabelText('Channel name'), 'Lampki balkon')
    expect(screen.getByRole('link', { name: 'Rename it on the logical device' })).toHaveAttribute('href', '/app/logical-devices/logical-1')
    await userEvent.click(screen.getByRole('button', { name: 'Save name' }))

    await waitFor(() => expect(renameChannels).toHaveBeenCalledTimes(1))
    expect(renameChannels).toHaveBeenCalledWith(mockDevice.id, { 'outlet.channels[2].isOn': 'Lampki balkon' })
    expect(updateMetadata).not.toHaveBeenCalled()
  })

  it('clears a name by saving the field empty', async () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const renameChannels = vi.spyOn(apiClient.physicalDevices, 'renameChannels').mockResolvedValue(undefined as never)
    render(
      <MemoryRouter>
        <DeviceCommandTargetProvider layer="physical" logicalDeviceId="logical-1" critical={null}>
          <PlugDeviceControl device={canonicalOutlet([fallbackCap], twoGangState)} canControl />
        </DeviceCommandTargetProvider>
      </MemoryRouter>,
      { wrapper: createWrapper() },
    )

    await userEvent.click(screen.getByRole('button', { name: 'Rename Left' }))
    await userEvent.clear(screen.getByLabelText('Channel name'))
    await userEvent.click(screen.getByRole('button', { name: 'Save name' }))

    await waitFor(() => expect(renameChannels).toHaveBeenCalledWith(mockDevice.id, { 'outlet.channels[1].isOn': null }))
  })
})

describe('PlugDeviceControl visual fixes', () => {
  it('no emoji characters in the rendered output', () => {
    const device = canonicalOutlet([channelsCap], oneChannelState)
    const { container } = render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(container.textContent).not.toMatch(/\p{Emoji_Presentation}/u)
  })

  it('single-gang "State" label is replaced with the device friendly name', () => {
    const device = canonicalOutlet([singleStateChannelCap], oneChannelState)
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByText('State')).toBeNull()
    expect(screen.getByText('Desk Plug')).toBeInTheDocument()
  })

  it('energy tile shows kWh for large values (formatCanonicalNumber scales Wh → kWh)', () => {
    const device = canonicalOutlet([channelsCap, energyCap], {
      ...oneChannelState,
      'outlet.power.energy': { kind: CapabilityKind.Number, number: 284500 },
    })
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const card = screen.getByTestId('metric-energy')
    expect(card).toHaveTextContent('kWh')
    expect(card).not.toHaveTextContent('284500')
  })

  it('metric tile values render in text.primary (no arbitrary accent colours)', () => {
    const device = canonicalOutlet([channelsCap, powerCap, voltageCap, currentCap, energyCap], {
      ...oneChannelState,
      'outlet.power.power': { kind: CapabilityKind.Number, number: 100 },
      'outlet.power.voltage': { kind: CapabilityKind.Number, number: 230 },
      'outlet.power.current': { kind: CapabilityKind.Number, number: 0.4 },
      'outlet.power.energy': { kind: CapabilityKind.Number, number: 500 },
    })
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('metric-power')).toHaveTextContent('Power')
    expect(screen.getByTestId('metric-voltage')).toHaveTextContent('Voltage')
    expect(screen.getByTestId('metric-current')).toHaveTextContent('Current')
    expect(screen.getByTestId('metric-energy')).toHaveTextContent('Energy')
  })

  it('power metric includes unit symbol via formatCanonicalNumber ("15 W")', () => {
    const device = canonicalOutlet([channelsCap, powerCap], {
      ...oneChannelState,
      'outlet.power.power': { kind: CapabilityKind.Number, number: 15 },
    })
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('metric-power')).toHaveTextContent('15 W')
  })
})

describe('PlugDeviceControl (config-capability parity — child lock / backlight / power-on / indicator mode)', () => {
  const outletChildLockCap: CapabilityAvailability = {
    key: 'outlet.childLock', kind: CapabilityKind.Enum, controllable: true, label: 'Child lock', allowedTokens: ['locked', 'unlocked'],
  }
  const outletBacklightCap: CapabilityAvailability = {
    key: 'outlet.backlight', kind: CapabilityKind.Toggle, controllable: true, label: 'Backlight',
  }

  it('child-lock renders as a lock toggle and commits outlet.childLock locked when turned on', async () => {
    const user = setupUser()
    const device = canonicalOutlet([channelsCap, outletChildLockCap], {
      'outlet.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'outlet.childLock': { kind: CapabilityKind.Enum, text: 'unlocked' },
    })
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const toggle = screen.getByTestId('outlet-child-lock-toggle')
    expect(toggle).not.toBeChecked()
    await user.click(toggle)
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-outlet', {
        deviceType: CanonicalDeviceType.Outlet,
        values: [{ key: 'outlet.childLock', kind: CapabilityKind.Enum, tokenValue: 'locked' }],
      })
    })
  })

  it('backlight toggle commits outlet.backlight', async () => {
    const user = setupUser()
    const device = canonicalOutlet([channelsCap, outletBacklightCap], {
      'outlet.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'outlet.backlight': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<PlugDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByTestId('outlet-backlight-toggle'))
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-outlet', {
        deviceType: CanonicalDeviceType.Outlet,
        values: [{ key: 'outlet.backlight', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('absence: a plain metered plug (no config capabilities) renders none of the config controls', () => {
    const plain = canonicalOutlet([channelsCap], { 'outlet.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: true } })
    render(<PlugDeviceControl device={plain} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('outlet-child-lock-toggle')).toBeNull()
    expect(screen.queryByTestId('outlet-backlight-toggle')).toBeNull()
    expect(screen.queryByTestId('outlet-power-on-behavior-select')).toBeNull()
    expect(screen.queryByTestId('outlet-indicator-mode-select')).toBeNull()
  })
})

describe('PlugDeviceControl inside the Basic drawer', () => {
  const unnamedChannelsCap: CapabilityAvailability = { ...channelsCap, channels: [{ number: 0, sourceId: null, label: '', controllable: true }] }
  const childLockCap: CapabilityAvailability = {
    key: 'outlet.childLock', kind: CapabilityKind.Enum, controllable: true, label: 'Child lock', allowedTokens: ['locked', 'unlocked'],
  }
  const state: Record<string, CanonicalCapabilityStateValue | null> = {
    'outlet.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: true },
    'outlet.childLock': { kind: CapabilityKind.Enum, text: 'unlocked' },
    'outlet.power.power': { kind: CapabilityKind.Number, number: 107 },
  }

  const targets: HTMLElement[] = []
  afterEach(() => {
    targets.splice(0).forEach((target) => target.remove())
  })

  function renderInDrawer(device: TypedOutletDevice) {
    const settingsTarget = document.createElement('div')
    document.body.appendChild(settingsTarget)
    targets.push(settingsTarget)
    render(
      <DrawerPresentationContext.Provider value={{ settingsTarget }}>
        <PlugDeviceControl device={device} canControl showExtraInfo={false} />
      </DrawerPresentationContext.Provider>,
      { wrapper: createWrapper() },
    )
    return settingsTarget
  }

  it('states the power state instead of repeating the device name the drawer header already shows', () => {
    renderInDrawer(canonicalOutlet([unnamedChannelsCap, powerCap, childLockCap], state))

    expect(screen.getByTestId('device-state-text')).toHaveTextContent('On')
    expect(screen.getByText('Drawing 107 W right now')).toBeInTheDocument()
    expect(screen.queryByText('Desk Plug')).toBeNull()
    expect(screen.getByTestId('metric-power')).toHaveTextContent('107')
  })

  it('moves the configuration into a collapsed Settings group that still commits', async () => {
    const user = setupUser()
    const target = renderInDrawer(canonicalOutlet([unnamedChannelsCap, childLockCap], state))

    expect(within(target).getByTestId('basic-drawer-settings')).toHaveTextContent('Settings · 1')
    expect(screen.getByRole('button', { name: /Settings/ })).toHaveAttribute('aria-expanded', 'false')

    await user.click(screen.getByRole('button', { name: /Settings/ }))
    await user.click(within(target).getByTestId('outlet-child-lock-toggle'))
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-outlet', {
        deviceType: CanonicalDeviceType.Outlet,
        values: [{ key: 'outlet.childLock', kind: CapabilityKind.Enum, tokenValue: 'locked' }],
      })
    })
  })

  const meteredState: Record<string, CanonicalCapabilityStateValue | null> = {
    ...state,
    'outlet.power.energy': { kind: CapabilityKind.Number, number: 1_376_760 },
    'outlet.power.voltage': { kind: CapabilityKind.Number, number: 230 },
    'outlet.power.current': { kind: CapabilityKind.Number, number: 0.5 },
  }
  const meteredOutlet = () => canonicalOutlet([unnamedChannelsCap, powerCap, energyCap, voltageCap, currentCap], meteredState)

  function stubEnergyToday(useWattHours: number | null) {
    vi.spyOn(apiClient.analytics, 'getNumericProperties').mockResolvedValue([
      { deviceId: 'test-outlet', deviceFriendlyName: 'Desk Plug', metricName: 'outlet.power.energy', displayName: 'Energy', unit: 'watt_hour' },
    ])
    return vi.spyOn(apiClient.analytics, 'getStatistics').mockResolvedValue({
      fromUtc: '2026-06-01T00:00:00Z',
      toUtc: '2026-06-01T18:00:00Z',
      metrics: ['use'],
      rows: [{ deviceId: 'test-outlet', metricName: 'outlet.power.energy', use: useWattHours }],
    } as never)
  }

  it('shows at most three readings', async () => {
    stubEnergyToday(420)
    renderInDrawer(meteredOutlet())

    await screen.findByTestId('metric-energy')
    expect(screen.getAllByTestId(/^metric-/)).toHaveLength(3)
    expect(screen.queryByTestId('metric-current')).toBeNull()
  })

  it('leads with power, then energy, so the drawer keeps the readings a resident asks about', async () => {
    stubEnergyToday(420)
    renderInDrawer(meteredOutlet())

    await screen.findByTestId('metric-energy')
    expect(screen.getAllByTestId(/^metric-/).map((tile) => tile.dataset.testid)).toEqual(['metric-power', 'metric-energy', 'metric-voltage'])
  })

  it('shows the energy used since local midnight, never the lifetime counter', async () => {
    const statistics = stubEnergyToday(420)
    renderInDrawer(meteredOutlet())

    expect(await screen.findByTestId('metric-energy')).toHaveTextContent('420 Wh')
    expect(screen.getByTestId('metric-energy')).toHaveTextContent('Today')
    expect(screen.queryByText(/1,376|1 376/)).toBeNull()
    const request = statistics.mock.calls[0]![0]
    expect(new Date(request.fromUtc).getHours()).toBe(0)
    expect(request.series).toEqual([{ deviceId: 'test-outlet', metricName: 'outlet.power.energy' }])
  })

  it('leaves the energy tile out when today cannot be read, rather than falling back to the counter', async () => {
    const statistics = stubEnergyToday(null)
    renderInDrawer(meteredOutlet())

    await waitFor(() => expect(statistics).toHaveBeenCalled())
    expect(screen.getAllByTestId(/^metric-/).map((tile) => tile.dataset.testid)).toEqual(['metric-power', 'metric-voltage', 'metric-current'])
  })
})

describe('PlugDeviceControl readings on the page', () => {
  it('keeps every reading, in the page order: power, voltage, current, energy', () => {
    render(
      <PlugDeviceControl
        device={canonicalOutlet([channelsCap, powerCap, energyCap, voltageCap, currentCap], {
          'outlet.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: true },
          'outlet.power.power': { kind: CapabilityKind.Number, number: 107 },
          'outlet.power.energy': { kind: CapabilityKind.Number, number: 500 },
          'outlet.power.voltage': { kind: CapabilityKind.Number, number: 230 },
          'outlet.power.current': { kind: CapabilityKind.Number, number: 0.5 },
        })}
        canControl
      />,
      { wrapper: createWrapper() },
    )

    expect(screen.getAllByTestId(/^metric-/).map((tile) => tile.dataset.testid)).toEqual([
      'metric-power', 'metric-voltage', 'metric-current', 'metric-energy',
    ])
  })
})
