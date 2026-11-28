import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AlarmControlPanelDeviceControl } from './AlarmControlPanelDeviceControl'
import type { TypedAlarmControlPanelDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'

const ALL_TOKENS = [
  'disarmed', 'armed_home', 'armed_away', 'armed_night', 'armed_vacation', 'armed_custom_bypass',
  'pending', 'arming', 'disarming', 'triggered',
]

const mockDevice: TypedAlarmControlPanelDevice = {
  id: 'test-alarm',
  deviceType: 'AlarmControlPanel',
  sourceId: 'src-a1',
  friendlyName: 'Front Door Keypad',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-10T10:00:00Z',
  lastSeenAtUtc: '2026-06-10T10:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-alarm',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
}

function createWrapper() {
  const qc = new QueryClient({ defaultOptions: { mutations: { retry: false } } })
  return function Wrapper({ children }: { children: React.ReactNode }) {
    return <QueryClientProvider client={qc}>{children}</QueryClientProvider>
  }
}

function buildDevice(
  overrides: {
    state?: string | null
    controllable?: boolean
    allowedTokens?: string[]
    batteryLow?: boolean | null
  } = {},
): TypedAlarmControlPanelDevice {
  const controllable = overrides.controllable ?? true
  const allowedTokens = overrides.allowedTokens ?? ALL_TOKENS

  const capabilities: CapabilityAvailability[] = [
    {
      key: 'alarmcontrolpanel.state',
      kind: CapabilityKind.Enum,
      controllable,
      label: 'State',
      allowedTokens,
    },
  ]
  const canonicalState: Record<string, CanonicalCapabilityStateValue | null> = {}
  if (overrides.state !== undefined && overrides.state !== null) {
    canonicalState['alarmcontrolpanel.state'] = { kind: CapabilityKind.Enum, text: overrides.state }
  } else {
    canonicalState['alarmcontrolpanel.state'] = null
  }
  if (overrides.batteryLow !== undefined && overrides.batteryLow !== null) {
    capabilities.push({ key: 'alarmcontrolpanel.batteryLow', kind: CapabilityKind.Toggle, controllable: false, label: 'Battery low' })
    canonicalState['alarmcontrolpanel.batteryLow'] = { kind: CapabilityKind.Toggle, toggle: overrides.batteryLow }
  }

  return {
    ...mockDevice,
    availabilityDescriptor: { deviceType: 'AlarmControlPanel', capabilities },
    canonicalState,
  }
}

function renderControl(
  overrides: Parameters<typeof buildDevice>[0] = {},
  props: { canControl?: boolean; compact?: boolean } = {},
) {
  return render(
    <AlarmControlPanelDeviceControl
      device={buildDevice(overrides)}
      canControl={props.canControl ?? true}
      compact={props.compact}
    />,
    { wrapper: createWrapper() },
  )
}

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

describe('AlarmControlPanelDeviceControl (rendering)', () => {
  it('renders a status chip with the formatted current state token', () => {
    renderControl({ state: 'armed_away' })
    expect(screen.getByText('Armed away')).toBeInTheDocument()
  })

  it('shows a button per advertised arm target plus a Disarm button', () => {
    renderControl({ state: 'disarmed' })
    expect(screen.getByRole('button', { name: /arm home/i })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /arm away/i })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /arm night/i })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^disarm$/i })).toBeInTheDocument()
  })

  it('only renders the arm targets the descriptor advertises', () => {
    renderControl({ state: 'disarmed', allowedTokens: ['disarmed', 'armed_home', 'armed_away'] })
    expect(screen.getByRole('button', { name: /arm home/i })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /arm away/i })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /arm night/i })).toBeNull()
    expect(screen.queryByRole('button', { name: /arm vacation/i })).toBeNull()
  })

  it('shows a Battery Low chip when batteryLow=true', () => {
    renderControl({ state: 'disarmed', batteryLow: true })
    expect(screen.getByText('Battery low')).toBeInTheDocument()
  })

  it('does NOT show a Battery Low chip when batteryLow=false', () => {
    renderControl({ state: 'disarmed', batteryLow: false })
    expect(screen.queryByText('Battery low')).toBeNull()
  })

  it('disables the active state button (no-op self-command)', () => {
    renderControl({ state: 'armed_away' })
    expect(screen.getByRole('button', { name: /arm away/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /^disarm$/i })).not.toBeDisabled()
  })

  it('Disarmed status chip has a success/positive tone (not the default grey)', () => {
    renderControl({ state: 'disarmed' })
    const { container } = renderControl({ state: 'disarmed' })
    expect(container.querySelector('.MuiChip-colorSuccess')).toBeInTheDocument()
  })

  it('Disarm button is de-emphasised (text/low-emphasis) when already disarmed', () => {
    renderControl({ state: 'disarmed' })
    const disarmBtn = screen.getAllByRole('button', { name: /^disarm$/i })[0]
    expect(disarmBtn).toHaveClass('MuiButton-text')
    expect(disarmBtn).not.toHaveClass('MuiButton-contained')
  })

  it('disables all buttons while a transition is in flight (state=arming)', () => {
    renderControl({ state: 'arming' })
    expect(screen.getByRole('button', { name: /arm home/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /^disarm$/i })).toBeDisabled()
  })

  it('disables all buttons when the state capability is not controllable', () => {
    renderControl({ state: 'disarmed', controllable: false })
    expect(screen.getByRole('button', { name: /arm away/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /^disarm$/i })).toBeDisabled()
  })

  it('disables all buttons when canControl=false', () => {
    renderControl({ state: 'disarmed' }, { canControl: false })
    expect(screen.getByRole('button', { name: /arm away/i })).toBeDisabled()
  })

  describe('compact view', () => {
    it('renders the disarmed status label', () => {
      renderControl({ state: 'disarmed' }, { compact: true })
      expect(screen.getByText('Disarmed')).toBeInTheDocument()
    })

    it('renders the triggered status label', () => {
      renderControl({ state: 'triggered' }, { compact: true })
      expect(screen.getByText('Triggered')).toBeInTheDocument()
    })
  })
})

describe('AlarmControlPanelDeviceControl (canonical command emission)', () => {
  it('clicking Arm Away commits alarmcontrolpanel.state=armed_away with the AlarmControlPanel device type', async () => {
    const user = setupUser()
    renderControl({ state: 'disarmed' })

    await user.click(screen.getByRole('button', { name: /arm away/i }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-alarm', {
        deviceType: CanonicalDeviceType.AlarmControlPanel,
        values: [{ key: 'alarmcontrolpanel.state', kind: CapabilityKind.Enum, tokenValue: 'armed_away' }],
      })
    })
  })

  it('clicking Disarm from an armed state commits alarmcontrolpanel.state=disarmed', async () => {
    const user = setupUser()
    renderControl({ state: 'armed_away' })

    await user.click(screen.getByRole('button', { name: /^disarm$/i }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-alarm', {
        deviceType: CanonicalDeviceType.AlarmControlPanel,
        values: [{ key: 'alarmcontrolpanel.state', kind: CapabilityKind.Enum, tokenValue: 'disarmed' }],
      })
    })
  })

  it('never sends a transitional token: there is no button for pending/arming/disarming/triggered', () => {
    renderControl({ state: 'disarmed' })
    expect(screen.queryByRole('button', { name: /pending/i })).toBeNull()
    expect(screen.queryByRole('button', { name: /triggered/i })).toBeNull()
  })

  it('clicking a disabled button (canControl=false) emits nothing', async () => {
    const user = setupUser({ pointerEventsCheck: 0 })
    renderControl({ state: 'disarmed' }, { canControl: false })

    await user.click(screen.getByRole('button', { name: /arm away/i }))

    expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).not.toHaveBeenCalled()
  })
})
