import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { VacuumDeviceControl } from './VacuumDeviceControl'
import type { TypedVacuumDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'

const activityCap: CapabilityAvailability = {
  key: 'vacuum.activity',
  kind: CapabilityKind.Enum,
  controllable: false,
  label: 'Activity',
  allowedTokens: ['cleaning', 'docked', 'idle', 'paused', 'returning', 'error'],
}

const commandCap: CapabilityAvailability = {
  key: 'vacuum.command',
  kind: CapabilityKind.Enum,
  controllable: true,
  label: 'Command',
  allowedTokens: ['start', 'pause', 'stop', 'return_to_base', 'locate'],
}

const fanSpeedCap: CapabilityAvailability = {
  key: 'vacuum.fanSpeed',
  kind: CapabilityKind.OpenEnum,
  controllable: true,
  label: 'Fan speed',
  allowedTokens: ['low', 'medium', 'high', 'max'],
}

const batteryCap: CapabilityAvailability = {
  key: 'vacuum.batteryLevel',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Battery level',
  unit: '%',
  min: 0,
  max: 100,
  step: null,
}

const baseMockDevice: TypedVacuumDevice = {
  id: 'test-vacuum',
  deviceType: 'Vacuum',
  sourceId: 'src-1',
  friendlyName: 'Test Vacuum',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-10T12:00:00Z',
  lastSeenAtUtc: '2026-06-10T12:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-vacuum',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  unmappedProperties: [],
}

function mkDevice(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedVacuumDevice {
  return {
    ...baseMockDevice,
    availabilityDescriptor: { deviceType: 'Vacuum', capabilities },
    canonicalState,
  }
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

describe('VacuumDeviceControl — activity + battery display', () => {
  it('renders the canonical activity token (formatted) as a read-only badge', () => {
    const device = mkDevice(
      [activityCap],
      { 'vacuum.activity': { kind: CapabilityKind.Enum, text: 'cleaning' } },
    )
    render(<VacuumDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getAllByText('Cleaning').length).toBeGreaterThan(0)
  })

  it('renders the battery percentage chip from canonical state', () => {
    const device = mkDevice(
      [activityCap, batteryCap],
      {
        'vacuum.activity': { kind: CapabilityKind.Enum, text: 'docked' },
        'vacuum.batteryLevel': { kind: CapabilityKind.Number, number: 73 },
      },
    )
    render(<VacuumDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('vacuum-battery-chip')).toHaveTextContent('73 %')
  })

  it('compact view shows activity + battery (MUI icon, no emoji)', () => {
    const device = mkDevice(
      [activityCap, batteryCap],
      {
        'vacuum.activity': { kind: CapabilityKind.Enum, text: 'returning' },
        'vacuum.batteryLevel': { kind: CapabilityKind.Number, number: 40 },
      },
    )
    const { container } = render(<VacuumDeviceControl device={device} canControl compact />, { wrapper: createWrapper() })
    expect(screen.getByText(/Returning/)).toBeInTheDocument()
    expect(screen.getByText(/40\s%/)).toBeInTheDocument()
    expect(container.textContent).not.toMatch(/🤖/)
  })

  it('the Locate command button is labelled (not an unlabelled icon-only button)', () => {
    const device = mkDevice(
      [commandCap, activityCap],
      { 'vacuum.activity': { kind: CapabilityKind.Enum, text: 'idle' } },
    )
    render(<VacuumDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('button', { name: /Locate/i })).toBeInTheDocument()
    expect(screen.getByTestId('vacuum-cmd-locate')).toHaveTextContent('Locate')
  })
})

describe('VacuumDeviceControl — command verbs commit canonical vacuum.command', () => {
  const cases: Array<{ testid: string; verb: string }> = [
    { testid: 'vacuum-cmd-start', verb: 'start' },
    { testid: 'vacuum-cmd-pause', verb: 'pause' },
    { testid: 'vacuum-cmd-stop', verb: 'stop' },
    { testid: 'vacuum-cmd-return', verb: 'return_to_base' },
    { testid: 'vacuum-cmd-locate', verb: 'locate' },
  ]

  for (const { testid, verb } of cases) {
    it(`sends canonicalEnum vacuum.command='${verb}' when the ${verb} button is clicked`, async () => {
      const user = setupUser()
      const device = mkDevice(
        [commandCap, activityCap],
        { 'vacuum.activity': { kind: CapabilityKind.Enum, text: 'idle' } },
      )
      render(<VacuumDeviceControl device={device} canControl />, { wrapper: createWrapper() })

      await user.click(screen.getByTestId(testid))

      await waitFor(() => {
        expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-vacuum', {
          deviceType: CanonicalDeviceType.Vacuum,
          values: [{ key: 'vacuum.command', kind: CapabilityKind.Enum, tokenValue: verb }],
        })
      })
    })
  }

  it('disables the command buttons when the command capability is not controllable', () => {
    const device = mkDevice(
      [{ ...commandCap, controllable: false }, activityCap],
      { 'vacuum.activity': { kind: CapabilityKind.Enum, text: 'docked' } },
    )
    render(<VacuumDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('vacuum-cmd-start')).toBeDisabled()
  })
})

describe('VacuumDeviceControl — fanSpeed OpenEnum', () => {
  it('renders the per-instance speed options from the descriptor', () => {
    const device = mkDevice(
      [commandCap, fanSpeedCap],
      { 'vacuum.fanSpeed': { kind: CapabilityKind.OpenEnum, text: 'medium' } },
    )
    render(<VacuumDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('vacuum-fan-speed-select')).toBeInTheDocument()
  })

  it('labels a suction scale by the capability, and a clean-mode list as a cleaning mode', () => {
    const state = { 'vacuum.fanSpeed': { kind: CapabilityKind.OpenEnum, text: 'medium' } } as const
    const scale = {
      ...fanSpeedCap,
      options: [
        { token: 'low', semantics: ['min'] },
        { token: 'max', semantics: ['max'] },
      ],
    }
    const { unmount } = render(<VacuumDeviceControl device={mkDevice([commandCap, scale], state)} canControl />, {
      wrapper: createWrapper(),
    })
    expect(screen.getByText('Fan speed')).toBeInTheDocument()
    unmount()

    const modes = {
      ...fanSpeedCap,
      options: [
        { token: 'low', semantics: ['vacuum'] },
        { token: 'max', semantics: ['vacuum_then_mop', 'deep_clean'] },
      ],
    }
    render(<VacuumDeviceControl device={mkDevice([commandCap, modes], state)} canControl />, {
      wrapper: createWrapper(),
    })
    expect(screen.getByText('Cleaning mode')).toBeInTheDocument()
    expect(screen.queryByText('Fan speed')).not.toBeInTheDocument()
  })

  it('keeps a label the plugin chose, even when the options are cleaning methods', () => {
    const named = { ...fanSpeedCap, label: 'Suction and mop', options: [{ token: 'low', semantics: ['mop'] }] }
    render(
      <VacuumDeviceControl
        device={mkDevice([commandCap, named], { 'vacuum.fanSpeed': { kind: CapabilityKind.OpenEnum, text: 'low' } })}
        canControl
      />,
      { wrapper: createWrapper() },
    )
    expect(screen.getByText('Suction and mop')).toBeInTheDocument()
    expect(screen.queryByText('Cleaning mode')).not.toBeInTheDocument()
  })

  it('sends canonicalOpenEnum vacuum.fanSpeed when a speed is selected', async () => {
    const user = setupUser()
    const device = mkDevice(
      [commandCap, fanSpeedCap],
      { 'vacuum.fanSpeed': { kind: CapabilityKind.OpenEnum, text: 'low' } },
    )
    render(<VacuumDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByTestId('vacuum-fan-speed-select').querySelector('[role="combobox"]')!)
    await user.click(await screen.findByRole('option', { name: 'Max' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-vacuum', {
        deviceType: CanonicalDeviceType.Vacuum,
        values: [{ key: 'vacuum.fanSpeed', kind: CapabilityKind.OpenEnum, textValue: 'max' }],
      })
    })
  })
})
