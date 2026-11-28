import { screen, waitFor } from '@testing-library/react'
import { render } from '../../../test/render'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { resetAuthStore, useAuthStore } from '../../auth/authStore'
import { buildUser } from '../../../test/fixtures'
import { SwitchDeviceControl } from './SwitchDeviceControl'
import { DrawerPresentationContext } from './drawerPresentation'
import type { TypedSwitchDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'

const mockDevice: TypedSwitchDevice = {
  id: 'test-switch',
  deviceType: 'Switch',
  sourceId: 'src-1',
  friendlyName: 'Wall Switch',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-01T18:00:00Z',
  lastSeenAtUtc: '2026-06-01T18:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-switch',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
}

const twoChannelState: Record<string, CanonicalCapabilityStateValue | null> = {
  'switch.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: true },
  'switch.channels[1].isOn': { kind: CapabilityKind.Toggle, toggle: false },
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
  key: 'switch.channels',
  kind: CapabilityKind.Channel,
  controllable: true,
  label: 'Channels',
  channels: [
    { number: 0, sourceId: null, label: 'Left' , controllable: true },
    { number: 1, sourceId: null, label: 'Right' , controllable: true },
  ],
}
const backlightCap: CapabilityAvailability = { key: 'switch.backlight', kind: CapabilityKind.Toggle, controllable: true, label: 'Backlight' }
const powerOnCap: CapabilityAvailability = {
  key: 'switch.powerOnBehavior',
  kind: CapabilityKind.Enum,
  controllable: true,
  label: 'Power on behavior',
  allowedTokens: ['stay_off', 'turn_on', 'previous'],
}
const childLockCap: CapabilityAvailability = {
  key: 'switch.childLock',
  kind: CapabilityKind.Enum,
  controllable: true,
  label: 'Child lock',
  allowedTokens: ['locked', 'unlocked'],
}
const indicatorModeCap: CapabilityAvailability = {
  key: 'switch.indicatorMode',
  kind: CapabilityKind.OpenEnum,
  controllable: true,
  label: 'Indicator mode',
  allowedTokens: ['off', 'off/on', 'on/off', 'on'],
}

function canonicalSwitch(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedSwitchDevice {
  return { ...mockDevice, availabilityDescriptor: { deviceType: 'Switch', capabilities }, canonicalState }
}

describe('SwitchDeviceControl (canonical descriptor rendering)', () => {
  it('renders controls from the descriptor when canonicalState is null (no MQTT state reported yet)', () => {
    const device: TypedSwitchDevice = {
      ...mockDevice,
      availabilityDescriptor: { deviceType: 'Switch', capabilities: [channelsCap, backlightCap, powerOnCap] },
      canonicalState: null,
    }
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getAllByTestId('device-toggle-input').length).toBeGreaterThan(0)
    expect(screen.getByTestId('device-toggle-switch-backlight')).toBeInTheDocument()
    expect(screen.getByTestId('power-on-behavior-select')).toBeInTheDocument()
  })

  it('absence: the backlight control is NOT in the DOM when the descriptor omits switch.backlight', () => {
    const device = canonicalSwitch([channelsCap], {})
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('device-toggle-switch-backlight')).toBeNull()
  })

  it('absence: the power-on-behavior select is NOT in the DOM when the descriptor omits switch.powerOnBehavior', () => {
    const device = canonicalSwitch([channelsCap, backlightCap], {})
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByText('Power on behavior')).toBeNull()
    expect(screen.queryByText('Power On Behavior')).toBeNull()
  })

  it('renders the channel group when switch.channels is present, reading per-channel values from canonicalState', async () => {
    const user = setupUser()
    const device = canonicalSwitch([channelsCap], twoChannelState)
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const toggles = screen.getAllByTestId('device-toggle-input')
    expect(toggles).toHaveLength(2)
    await user.click(toggles[1])
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-switch', {
        deviceType: CanonicalDeviceType.Switch,
        values: [{ key: 'switch.channels[1].isOn', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('renders every channelLabels declaration without state and ignores undeclared state keys', () => {
    const device = canonicalSwitch([{
      key: 'switch.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels',
      channelLabels: [{ index: 4, label: 'Button' }],
    }], { 'switch.channels[99].isOn': { kind: CapabilityKind.Toggle, toggle: true } })
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Button')).toBeInTheDocument()
    expect(screen.getAllByTestId('device-toggle-input')).toHaveLength(1)
    expect(screen.getAllByTestId('device-toggle-input')[0]).not.toBeChecked()
  })

  it('reflects each gang on/off + label from the canonical surface (Left ON from canonicalState, Right OFF)', () => {
    const device = canonicalSwitch([channelsCap], twoChannelState)
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Left')).toBeInTheDocument()
    expect(screen.getByText('Right')).toBeInTheDocument()
    const toggles = screen.getAllByTestId('device-toggle-input')
    expect(toggles[0]).toBeChecked()
    expect(toggles[1]).not.toBeChecked()
  })

  it('does not show state-only gangs when the descriptor omits channel declarations', () => {
    const device = canonicalSwitch(
      [{ key: 'switch.channels', kind: CapabilityKind.Channel, controllable: true, label: 'Channels' }],
      twoChannelState,
    )
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryAllByTestId('device-toggle-input')).toHaveLength(0)
  })

  it('controllability: switch.channels controllable:false disables every channel toggle even with canControl true', () => {
    const device = canonicalSwitch([{
      ...channelsCap,
      controllable: false,
      channels: channelsCap.channels?.map((channel) => ({ ...channel, controllable: false })),
    }], twoChannelState)
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    screen.getAllByTestId('device-toggle-input').forEach((input) => {
      expect(input).toBeDisabled()
    })
  })

  it('reflects the canonical backlight toggle value when switch.backlight is present', () => {
    const device = canonicalSwitch([channelsCap, backlightCap], {
      'switch.backlight': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const backlightSwitch = screen.getByTestId('device-toggle-switch-backlight').querySelector('input')
    expect(backlightSwitch).toBeChecked()
  })

  it('backlight on the canonical path: toggling commits switch.backlight to the canonical endpoint', async () => {
    const user = setupUser()
    const device = canonicalSwitch([channelsCap, backlightCap], {
      'switch.backlight': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const backlightInput = screen.getByTestId('device-toggle-switch-backlight').querySelector('input')!
    await user.click(backlightInput)
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-switch', {
        deviceType: CanonicalDeviceType.Switch,
        values: [{ key: 'switch.backlight', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('a select with no reported value reads "Not set" instead of rendering blank', () => {
    const device = canonicalSwitch([channelsCap, powerOnCap], {})
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByRole('combobox')).toHaveTextContent('Not set')
  })

  it('power-on-behavior select renders CANONICAL allowedTokens with friendly labels and commits the canonical token', async () => {
    const user = setupUser()
    const device = canonicalSwitch([channelsCap, powerOnCap], {})
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByText('Power on behavior')).toBeInTheDocument()
    await user.click(screen.getByRole('combobox'))
    expect(screen.getByRole('option', { name: 'Stay off' })).toBeInTheDocument()
    await user.click(screen.getByRole('option', { name: 'Turn on' }))
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-switch', {
        deviceType: CanonicalDeviceType.Switch,
        values: [{ key: 'switch.powerOnBehavior', kind: CapabilityKind.Enum, tokenValue: 'turn_on' }],
      })
    })
  })

  it('child-lock renders as a lock TOGGLE (not a select) and commits switch.childLock locked when turned on', async () => {
    const user = setupUser()
    const device = canonicalSwitch([channelsCap, childLockCap], { 'switch.childLock': { kind: CapabilityKind.Enum, text: 'unlocked' } })
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const toggle = screen.getByTestId('child-lock-toggle')
    expect(toggle).not.toBeChecked()
    await user.click(toggle)
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-switch', {
        deviceType: CanonicalDeviceType.Switch,
        values: [{ key: 'switch.childLock', kind: CapabilityKind.Enum, tokenValue: 'locked' }],
      })
    })
  })

  it('indicator-mode select (OpenEnum) renders the device option labels and commits switch.indicatorMode', async () => {
    const user = setupUser()
    const device = canonicalSwitch([channelsCap, indicatorModeCap], { 'switch.indicatorMode': { kind: CapabilityKind.OpenEnum, text: 'off' } })
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: 'On / Off' }))
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-switch', {
        deviceType: CanonicalDeviceType.Switch,
        values: [{ key: 'switch.indicatorMode', kind: CapabilityKind.OpenEnum, textValue: 'on/off' }],
      })
    })
  })

  it('channels on the canonical path: a gang toggle commits switch.channels[i].isOn to the canonical endpoint', async () => {
    const user = setupUser()
    const device = canonicalSwitch([channelsCap, powerOnCap], twoChannelState)
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const toggles = screen.getAllByTestId('device-toggle-input')
    await user.click(toggles[1])
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-switch', {
        deviceType: CanonicalDeviceType.Switch,
        values: [{ key: 'switch.channels[1].isOn', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })
})

const singleStateCap: CapabilityAvailability = {
  key: 'switch.channels',
  kind: CapabilityKind.Channel,
  controllable: true,
  label: 'Channels',
  channels: [{ number: 0, sourceId: null, label: 'State' , controllable: true }],
}

describe('SwitchDeviceControl — naming a channel in place', () => {
  const fallbackCap: CapabilityAvailability = {
    ...channelsCap,
    channels: [
      { number: 0, sourceId: null, label: 'Left', controllable: true },
      { number: 1, sourceId: null, label: 'State', controllable: true },
    ],
  }

  afterEach(() => resetAuthStore())

  it('offers an administrator the pencil beside each channel name and saves it on the logical device', async () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    vi.spyOn(apiClient.logicalDevices, 'get').mockResolvedValue({ friendlyName: 'Wall Switch' } as never)
    const updateMetadata = vi.spyOn(apiClient.devices, 'updateMetadata').mockResolvedValue(undefined as never)
    render(<SwitchDeviceControl device={canonicalSwitch([fallbackCap], twoChannelState)} canControl />, { wrapper: createWrapper() })

    expect(screen.getAllByTestId('channel-rename-button')).toHaveLength(2)
    await userEvent.click(screen.getByRole('button', { name: 'Rename Channel 2' }))
    await userEvent.type(screen.getByLabelText('Channel name'), 'Reading light')
    await userEvent.click(screen.getByRole('button', { name: 'Save name' }))

    await waitFor(() => expect(updateMetadata).toHaveBeenCalledWith(mockDevice.id, {
      friendlyName: 'Wall Switch',
      capabilityFriendlyNames: { 'switch.channels[1].isOn': 'Reading light' },
    }))
  })

  it('shows no pencil to someone who may not manage devices', () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser(['devices.view', 'devices.control']) })
    render(<SwitchDeviceControl device={canonicalSwitch([fallbackCap], twoChannelState)} canControl />, { wrapper: createWrapper() })

    expect(screen.queryByTestId('channel-rename-button')).toBeNull()
  })

  it('leaves a lone unlabelled channel to the device name, in the full control and the compact card', () => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser() })
    const lone = canonicalSwitch([singleStateCap], { 'switch.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: true } })
    const { unmount } = render(<SwitchDeviceControl device={lone} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('channel-rename-button')).toBeNull()
    unmount()

    render(<SwitchDeviceControl device={lone} canControl compact />, { wrapper: createWrapper() })
    expect(screen.queryByText(/Channel 1/)).toBeNull()
  })
})

describe('SwitchDeviceControl channel names and state words', () => {
  const ordinalCap: CapabilityAvailability = {
    ...channelsCap,
    channels: [
      { number: 0, sourceId: null, label: 'state_l1', controllable: true },
      { number: 1, sourceId: null, label: 'State L2', controllable: true },
    ],
  }

  it('names channels a driver labelled with a generic property name by position, in the full control and the compact card', () => {
    const device = canonicalSwitch([ordinalCap], twoChannelState)
    const { unmount } = render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Channel 1')).toBeInTheDocument()
    expect(screen.getByText('Channel 2')).toBeInTheDocument()
    expect(screen.queryByText(/state/i)).toBeNull()
    unmount()

    render(<SwitchDeviceControl device={device} canControl compact />, { wrapper: createWrapper() })
    expect(screen.getByText('Channel 1')).toBeInTheDocument()
    expect(screen.getByText('Channel 2')).toBeInTheDocument()
  })

  it('writes channel state in sentence case', () => {
    render(<SwitchDeviceControl device={canonicalSwitch([channelsCap], twoChannelState)} canControl />, { wrapper: createWrapper() })

    expect(screen.getAllByTestId('device-state-text').map((node) => node.textContent)).toEqual(['On', 'Off'])
  })

  it('spells the compact backlight toggle out, with the descriptor label when it has one', () => {
    const state = { ...twoChannelState, 'switch.backlight': { kind: CapabilityKind.Toggle, toggle: true } as CanonicalCapabilityStateValue }
    const { unmount } = render(<SwitchDeviceControl device={canonicalSwitch([channelsCap, backlightCap], state)} canControl compact />, { wrapper: createWrapper() })
    expect(screen.getByText('Backlight')).toBeInTheDocument()
    expect(screen.queryByText('BL')).toBeNull()
    unmount()

    render(<SwitchDeviceControl device={canonicalSwitch([channelsCap, { ...backlightCap, label: 'LED glow' }], state)} canControl compact />, { wrapper: createWrapper() })
    expect(screen.getByText('LED glow')).toBeInTheDocument()
  })
})

describe('SwitchDeviceControl visual fixes', () => {
  it('no emoji characters in the rendered output', () => {
    const device = canonicalSwitch([channelsCap], twoChannelState)
    const { container } = render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(container.textContent).not.toMatch(/\p{Emoji_Presentation}/u)
  })

  it('single-gang "State" label is replaced with the device friendly name', () => {
    const device = canonicalSwitch([singleStateCap], {
      'switch.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByText('State')).toBeNull()
    expect(screen.getByText('Wall Switch')).toBeInTheDocument()
  })

  it('multi-gang labels (Left/Right) are preserved as-is', () => {
    const device = canonicalSwitch([channelsCap], twoChannelState)
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Left')).toBeInTheDocument()
    expect(screen.getByText('Right')).toBeInTheDocument()
  })

  it('backlight section does NOT show "(ON)" or "(OFF)" — the toggle already shows state', () => {
    const device = canonicalSwitch([channelsCap, backlightCap], {
      'switch.backlight': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<SwitchDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByText(/\(ON\)/)).toBeNull()
    expect(screen.queryByText(/\(OFF\)/)).toBeNull()
  })
})

describe('SwitchDeviceControl inside the Basic drawer', () => {
  it('says "On" or "Off" for a lone unnamed channel, without the section heading or the device name', () => {
    const lone = canonicalSwitch([singleStateCap, childLockCap], {
      'switch.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'switch.childLock': { kind: CapabilityKind.Enum, text: 'unlocked' },
    })
    render(
      <DrawerPresentationContext.Provider value={{ settingsTarget: document.body }}>
        <SwitchDeviceControl device={lone} canControl />
      </DrawerPresentationContext.Provider>,
      { wrapper: createWrapper() },
    )

    expect(screen.getByTestId('device-state-text')).toHaveTextContent('On')
    expect(screen.queryByText('Wall Switch')).toBeNull()
    expect(screen.queryByText('Channels')).toBeNull()
    expect(screen.getByTestId('basic-drawer-settings')).toHaveTextContent('Settings · 1')
  })
})
