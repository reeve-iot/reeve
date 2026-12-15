import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { ApplianceDeviceControl } from './ApplianceDeviceControl'
import { formatRemainingTime } from './applianceState'
import type { TypedApplianceDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'

const baseDevice: TypedApplianceDevice = {
  id: 'test-washer',
  deviceType: 'Appliance',
  sourceId: 'src-washer-1',
  friendlyName: 'Washer',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-12-15T10:00:00Z',
  lastSeenAtUtc: '2026-12-15T10:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-washer',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  features: {},
  unmappedProperties: [],
}

function createWrapper() {
  const qc = new QueryClient({ defaultOptions: { mutations: { retry: false } } })
  return function Wrapper({ children }: { children: React.ReactNode }) {
    return <QueryClientProvider client={qc}>{children}</QueryClientProvider>
  }
}

const deviceClassCap: CapabilityAvailability = {
  key: 'appliance.deviceClass',
  kind: CapabilityKind.Enum,
  controllable: false,
  label: 'Device class',
  allowedTokens: ['laundry_washer'],
}

const stateCap: CapabilityAvailability = {
  key: 'appliance.operationalState',
  kind: CapabilityKind.Enum,
  controllable: false,
  label: 'Operational state',
  allowedTokens: ['stopped', 'running', 'paused', 'error'],
}

const commandCap = (allowedTokens = ['start', 'pause', 'resume', 'stop']): CapabilityAvailability => ({
  key: 'appliance.command',
  kind: CapabilityKind.Enum,
  controllable: true,
  label: 'Command',
  allowedTokens,
})

const modeCap: CapabilityAvailability = {
  key: 'appliance.mode',
  kind: CapabilityKind.OpenEnum,
  controllable: true,
  label: 'Mode',
  allowedTokens: ['Cotton', 'Synthetics', 'Quick 30'],
}

const phaseCap: CapabilityAvailability = { key: 'appliance.phase', kind: CapabilityKind.Text, controllable: false, label: 'Phase' }

const remainingCap: CapabilityAvailability = {
  key: 'appliance.remainingTime',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Remaining time',
  unit: 'second',
  min: 0,
  max: 259200,
}

const errorCap: CapabilityAvailability = { key: 'appliance.error', kind: CapabilityKind.Text, controllable: false, label: 'Error' }

function appliance(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedApplianceDevice {
  return { ...baseDevice, availabilityDescriptor: { deviceType: 'Appliance', capabilities }, canonicalState }
}

const washerIn = (operationalState: string | null, extra: Record<string, CanonicalCapabilityStateValue | null> = {}) =>
  appliance([deviceClassCap, stateCap, commandCap(), modeCap, phaseCap, remainingCap, errorCap], {
    'appliance.deviceClass': { kind: CapabilityKind.Enum, text: 'laundry_washer' },
    'appliance.operationalState': operationalState === null ? null : { kind: CapabilityKind.Enum, text: operationalState },
    'appliance.mode': { kind: CapabilityKind.OpenEnum, text: 'Cotton' },
    ...extra,
  })

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

describe('ApplianceDeviceControl', () => {
  it('Pause on a running appliance sends the pause verb on appliance.command', async () => {
    const user = setupUser()
    render(<ApplianceDeviceControl device={washerIn('running')} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: 'Pause' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-washer', {
        deviceType: CanonicalDeviceType.Appliance,
        values: [{ key: 'appliance.command', kind: CapabilityKind.Enum, tokenValue: 'pause' }],
      })
    })
  })

  it.each([
    ['stopped', ['Start'], ['Pause', 'Resume', 'Stop']],
    ['running', ['Pause', 'Stop'], ['Start', 'Resume']],
    ['paused', ['Resume', 'Stop'], ['Start', 'Pause']],
    ['error', ['Stop'], ['Start', 'Pause', 'Resume']],
  ])('in the %s state only the verbs the Operational State cluster accepts there are enabled', (state, enabled, disabled) => {
    render(<ApplianceDeviceControl device={washerIn(state)} canControl />, { wrapper: createWrapper() })

    for (const name of enabled) expect(screen.getByRole('button', { name })).toBeEnabled()
    for (const name of disabled) expect(screen.getByRole('button', { name })).toBeDisabled()
  })

  it('enables every declared verb while the operational state is unknown', () => {
    render(<ApplianceDeviceControl device={washerIn(null)} canControl />, { wrapper: createWrapper() })

    for (const name of ['Start', 'Pause', 'Resume', 'Stop']) expect(screen.getByRole('button', { name })).toBeEnabled()
  })

  it('offers only the verbs the device declares', () => {
    const device = appliance([stateCap, commandCap(['start', 'stop'])], {
      'appliance.operationalState': { kind: CapabilityKind.Enum, text: 'stopped' },
    })
    render(<ApplianceDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByRole('button', { name: 'Start' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Stop' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Pause' })).toBeNull()
    expect(screen.queryByRole('button', { name: 'Resume' })).toBeNull()
  })

  it('shows no command buttons for an appliance without appliance.command', () => {
    const device = appliance([deviceClassCap, stateCap], {
      'appliance.operationalState': { kind: CapabilityKind.Enum, text: 'running' },
    })
    render(<ApplianceDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.queryByRole('button', { name: 'Start' })).toBeNull()
    expect(screen.queryByRole('button', { name: 'Stop' })).toBeNull()
  })

  it('disables the verbs without control rights', () => {
    render(<ApplianceDeviceControl device={washerIn('running')} canControl={false} />, { wrapper: createWrapper() })

    expect(screen.getByRole('button', { name: 'Pause' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Stop' })).toBeDisabled()
  })

  it('names the state, the class, the phase and the time left', () => {
    const device = washerIn('running', {
      'appliance.phase': { kind: CapabilityKind.Text, text: 'Rinse' },
      'appliance.remainingTime': { kind: CapabilityKind.Number, number: 3900 },
    })
    render(<ApplianceDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByTestId('appliance-state')).toHaveTextContent('Running')
    expect(screen.getByText('Laundry washer · Rinse · 1 h 5 min left')).toBeInTheDocument()
  })

  it('shows the error the appliance reports', () => {
    const device = washerIn('error', { 'appliance.error': { kind: CapabilityKind.Text, text: 'Door open' } })
    render(<ApplianceDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByRole('alert')).toHaveTextContent('Door open')
  })

  it('picking a programme sends appliance.mode as an open enum value', async () => {
    const user = setupUser()
    render(<ApplianceDeviceControl device={washerIn('stopped')} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: /quick 30/i }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-washer', {
        deviceType: CanonicalDeviceType.Appliance,
        values: [{ key: 'appliance.mode', kind: CapabilityKind.OpenEnum, textValue: 'Quick 30' }],
      })
    })
  })

  it('compact view reports the state and the time left', () => {
    const device = washerIn('paused', { 'appliance.remainingTime': { kind: CapabilityKind.Number, number: 45 } })
    render(<ApplianceDeviceControl device={device} canControl compact />, { wrapper: createWrapper() })

    expect(screen.getByText('Paused · 45 s left')).toBeInTheDocument()
  })
})

describe('formatRemainingTime', () => {
  it.each([
    [0, '0 s'],
    [59, '59 s'],
    [60, '1 min'],
    [61, '2 min'],
    [3600, '1 h'],
    [3601, '1 h 1 min'],
    [259200, '72 h'],
  ])('%i seconds read as %s', (seconds, text) => {
    expect(formatRemainingTime(seconds)).toBe(text)
  })
})
