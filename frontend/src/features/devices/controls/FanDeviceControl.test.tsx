import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { FanDeviceControl } from './FanDeviceControl'
import type { TypedFanDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'

import { apiClient } from '../../../lib/api'

const mockDevice: TypedFanDevice = {
  id: 'test-fan',
  deviceType: 'Fan',
  sourceId: 'src-1',
  friendlyName: 'Test Fan',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-03-31T18:00:00Z',
  lastSeenAtUtc: '2026-03-31T18:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-fan',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  features: {
    isOn: true,
    fanMode: 'medium',
    availableFanModes: ['low', 'medium', 'high', 'auto'],
    oscillating: false,
  },
  unmappedProperties: [],
}

function createWrapper() {
  const qc = new QueryClient({
    defaultOptions: { mutations: { retry: false } },
  })
  return function Wrapper({ children }: { children: React.ReactNode }) {
    return <QueryClientProvider client={qc}>{children}</QueryClientProvider>
  }
}

function renderControl(
  overrides: { isOn?: boolean; fanMode?: string | null; oscillating?: boolean | null } = {},
  props: { canControl?: boolean; compact?: boolean } = {},
) {
  const isOn = overrides.isOn ?? true
  const fanMode = overrides.fanMode === undefined ? 'medium' : overrides.fanMode
  const oscillating = overrides.oscillating === undefined ? false : overrides.oscillating

  const capabilities: CapabilityAvailability[] = [
    { key: 'fan.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Is on' },
    { key: 'fan.fanMode', kind: CapabilityKind.Enum, controllable: true, label: 'Fan mode', allowedTokens: ['low', 'medium', 'high', 'auto'] },
    { key: 'fan.oscillating', kind: CapabilityKind.Toggle, controllable: true, label: 'Oscillating' },
  ]
  const canonicalState: Record<string, CanonicalCapabilityStateValue | null> = {
    'fan.isOn': { kind: CapabilityKind.Toggle, toggle: isOn },
    'fan.fanMode': { kind: CapabilityKind.Enum, text: fanMode },
    'fan.oscillating': oscillating === null ? null : { kind: CapabilityKind.Toggle, toggle: oscillating },
  }

  const device: TypedFanDevice = {
    ...mockDevice,
    availabilityDescriptor: { deviceType: 'Fan', capabilities },
    canonicalState,
  }
  return render(
    <FanDeviceControl
      device={device}
      canControl={props.canControl ?? true}
      compact={props.compact}
    />,
    { wrapper: createWrapper() },
  )
}

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

describe('FanDeviceControl', () => {
  describe('compact view', () => {
    it('renders mode text when On (friendly canonical-token label)', () => {
      renderControl({ isOn: true, fanMode: 'high' }, { compact: true })
      expect(screen.getByText('High')).toBeInTheDocument()
    })

    it('renders Off text when Off', () => {
      renderControl({ isOn: false }, { compact: true })
      expect(screen.getByText('Off')).toBeInTheDocument()
    })

    it('renders "On" when On but no mode set', () => {
      renderControl({ isOn: true, fanMode: null }, { compact: true })
      expect(screen.getByText('On')).toBeInTheDocument()
    })
  })

  describe('full view', () => {
    it('renders status text', () => {
      renderControl({ isOn: true })
      expect(screen.getByText('Running')).toBeInTheDocument()

      renderControl({ isOn: false })
      expect(screen.getByText('Stopped')).toBeInTheDocument()
    })

    it('sends a canonical fan.isOn Toggle when clicking switch', async () => {
      const user = setupUser()
      renderControl({ isOn: true })

      const sw = screen.getByRole('switch')
      await user.click(sw)

      await waitFor(() => {
        expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-fan', {
          deviceType: CanonicalDeviceType.Fan,
          values: [{ key: 'fan.isOn', kind: CapabilityKind.Toggle, boolValue: false }],
        })
      })
    })

    it('sends a canonical fan.fanMode token when clicking mode chip', async () => {
      const user = setupUser()
      renderControl({ isOn: true, fanMode: 'low' })

      await user.click(screen.getByRole('button', { name: /high/i }))

      await waitFor(() => {
        expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-fan', {
          deviceType: CanonicalDeviceType.Fan,
          values: [{ key: 'fan.fanMode', kind: CapabilityKind.Enum, tokenValue: 'high' }],
        })
      })
    })

    it('highlights active mode chip', () => {
      renderControl({ isOn: true, fanMode: 'medium' })

      const mediumChip = screen.getByRole('button', { name: /medium/i })
      expect(mediumChip).toHaveClass('MuiChip-filled')
      expect(mediumChip).toHaveClass('MuiChip-colorPrimary')

      const highChip = screen.getByRole('button', { name: /high/i })
      expect(highChip).toHaveClass('MuiChip-outlined')
    })

    it('sends a canonical fan.oscillating Toggle when clicking oscillation checkbox', async () => {
      const user = setupUser()
      renderControl({ isOn: true, oscillating: false })

      await user.click(screen.getByLabelText('Oscillate'))

      await waitFor(() => {
        expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-fan', {
          deviceType: CanonicalDeviceType.Fan,
          values: [{ key: 'fan.oscillating', kind: CapabilityKind.Toggle, boolValue: true }],
        })
      })
    })

    it('disables controls when canControl is false', () => {
      renderControl({}, { canControl: false })

      expect(screen.getByRole('switch')).toBeDisabled()
      screen.getAllByRole('button').forEach(chip => {
        expect(chip).toHaveAttribute('aria-disabled', 'true')
      })
      expect(screen.getByLabelText('Oscillate')).toBeDisabled()
    })

    it('disables mode and oscillation when fan is Off', () => {
      renderControl({ isOn: false })

      screen.getAllByRole('button').forEach(chip => {
        expect(chip).toHaveAttribute('aria-disabled', 'true')
      })
      expect(screen.getByLabelText('Oscillate')).toBeDisabled()
    })
  })
})

const isOnCap: CapabilityAvailability = { key: 'fan.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Is on' }
const fanModeCap: CapabilityAvailability = {
  key: 'fan.fanMode',
  kind: CapabilityKind.Enum,
  controllable: true,
  label: 'Fan mode',
  allowedTokens: ['stopped', 'low', 'medium', 'high', 'auto'],
}
const oscillatingCap: CapabilityAvailability = { key: 'fan.oscillating', kind: CapabilityKind.Toggle, controllable: true, label: 'Oscillating' }

function canonicalFan(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedFanDevice {
  return { ...mockDevice, availabilityDescriptor: { deviceType: 'Fan', capabilities }, canonicalState }
}

describe('FanDeviceControl (canonical descriptor rendering)', () => {
  it('absence: the oscillation control is NOT in the DOM when the descriptor omits fan.oscillating', () => {
    const device = canonicalFan([isOnCap, fanModeCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.fanMode': { kind: CapabilityKind.Enum, text: 'medium' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByLabelText('Oscillate')).toBeNull()
  })

  it('Enum options come from descriptor allowedTokens with friendly labels; the canonical token is the active chip', () => {
    const device = canonicalFan([isOnCap, fanModeCap, oscillatingCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.fanMode': { kind: CapabilityKind.Enum, text: 'high' },
      'fan.oscillating': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByRole('button', { name: 'High' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Low' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Stopped' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'High' })).toHaveClass('MuiChip-filled')
    expect(screen.getByRole('button', { name: 'Low' })).toHaveClass('MuiChip-outlined')
  })

  it('controllability: fan.fanMode controllable:false disables the mode chips even with canControl true', () => {
    const device = canonicalFan([isOnCap, { ...fanModeCap, controllable: false }], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.fanMode': { kind: CapabilityKind.Enum, text: 'low' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('button', { name: 'High' })).toHaveAttribute('aria-disabled', 'true')
  })

  it('interaction: clicking a mode chip commits the canonical fan.fanMode token to the canonical endpoint', async () => {
    const user = setupUser()
    const device = canonicalFan([isOnCap, fanModeCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.fanMode': { kind: CapabilityKind.Enum, text: 'low' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: 'High' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-fan', {
        deviceType: CanonicalDeviceType.Fan,
        values: [{ key: 'fan.fanMode', kind: CapabilityKind.Enum, tokenValue: 'high' }],
      })
    })
  })

  it('toggle: the on/off switch reflects the canonical toggle and commits a canonical fan.isOn Toggle', async () => {
    const user = setupUser()
    const device = canonicalFan([isOnCap, fanModeCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'fan.fanMode': { kind: CapabilityKind.Enum, text: 'low' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const sw = screen.getByRole('switch')
    expect(sw).not.toBeChecked()
    await user.click(sw)

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-fan', {
        deviceType: CanonicalDeviceType.Fan,
        values: [{ key: 'fan.isOn', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('interaction: clicking the oscillation checkbox commits a canonical fan.oscillating Toggle', async () => {
    const user = setupUser()
    const device = canonicalFan([isOnCap, fanModeCap, oscillatingCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.fanMode': { kind: CapabilityKind.Enum, text: 'low' },
      'fan.oscillating': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByLabelText('Oscillate'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-fan', {
        deviceType: CanonicalDeviceType.Fan,
        values: [{ key: 'fan.oscillating', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })
})

const presetModeCap: CapabilityAvailability = {
  key: 'fan.presetMode',
  kind: CapabilityKind.OpenEnum,
  controllable: true,
  label: 'Preset',
  allowedTokens: ['eco', 'sleep', 'boost'],
}

describe('FanDeviceControl (fan.presetMode)', () => {
  it('presence/options come from the descriptor fan.presetMode entry and the current value from canonicalState', () => {
    const device = canonicalFan([isOnCap, presetModeCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.presetMode': { kind: CapabilityKind.OpenEnum, text: 'sleep' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Preset')).toBeInTheDocument()
    expect(screen.getByRole('combobox')).toHaveTextContent('Sleep')
  })

  it('preset dropdown options use formatCanonicalToken (humanized, not raw lowercase)', async () => {
    const normalPresetCap: CapabilityAvailability = {
      key: 'fan.presetMode',
      kind: CapabilityKind.OpenEnum,
      controllable: true,
      label: 'Preset',
      allowedTokens: ['normal', 'eco', 'sleep', 'boost'],
    }
    const user = setupUser()
    const device = canonicalFan([isOnCap, normalPresetCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.presetMode': null,
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    await user.click(screen.getByRole('combobox'))
    expect(screen.getByRole('option', { name: 'Normal' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Eco' })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: 'normal' })).toBeNull()
  })

  it('absent from the descriptor → the preset control is NOT in the DOM', () => {
    const device = canonicalFan([isOnCap, fanModeCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.fanMode': { kind: CapabilityKind.Enum, text: 'low' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByText('Preset')).toBeNull()
    expect(screen.queryByRole('combobox')).toBeNull()
  })

  it('choosing an option commits a canonical fan.presetMode OpenEnum command', async () => {
    const user = setupUser()
    const device = canonicalFan([isOnCap, presetModeCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.presetMode': null,
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: 'Eco' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-fan', {
        deviceType: CanonicalDeviceType.Fan,
        values: [{ key: 'fan.presetMode', kind: CapabilityKind.OpenEnum, textValue: 'eco' }],
      })
    })
  })

  it('preset dropdown is disabled when the fan is off', () => {
    const device = canonicalFan([isOnCap, presetModeCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'fan.presetMode': { kind: CapabilityKind.OpenEnum, text: 'eco' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('combobox')).toHaveAttribute('aria-disabled', 'true')
  })

  it('preset dropdown is disabled when canControl is false', () => {
    const device = canonicalFan([isOnCap, presetModeCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.presetMode': { kind: CapabilityKind.OpenEnum, text: 'boost' },
    })
    render(<FanDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
    expect(screen.getByRole('combobox')).toHaveAttribute('aria-disabled', 'true')
  })

  it('preset dropdown is disabled when descriptor controllable:false (even with canControl true)', () => {
    const device = canonicalFan([isOnCap, { ...presetModeCap, controllable: false }], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.presetMode': { kind: CapabilityKind.OpenEnum, text: 'eco' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('combobox')).toHaveAttribute('aria-disabled', 'true')
  })
})

const percentCap: CapabilityAvailability = {
  key: 'fan.percent',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Speed',
  unit: 'percent',
  min: 0,
  max: 100,
}

describe('FanDeviceControl (fan.percent — speed slider)', () => {
  it('renders the speed slider seeded from the canonical value when the descriptor advertises fan.percent', () => {
    const device = canonicalFan([isOnCap, percentCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.percent': { kind: CapabilityKind.Number, number: 25 },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const slider = screen.getByRole('slider', { name: 'Fan speed' })
    expect(slider).toBeInTheDocument()
    expect(slider).toHaveValue('25')
    expect(screen.getByTestId('fan-percent')).toHaveTextContent('25 %')
  })

  it('absence: the speed slider is NOT in the DOM when the descriptor omits fan.percent (e.g. office-desk-fan)', () => {
    const device = canonicalFan([isOnCap, fanModeCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.fanMode': { kind: CapabilityKind.Enum, text: 'medium' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('fan-percent')).toBeNull()
    expect(screen.queryByRole('slider', { name: 'Fan speed' })).toBeNull()
  })

  it('interaction: dragging the speed slider commits a canonical fan.percent Number to the canonical endpoint', async () => {
    const user = setupUser()
    const device = canonicalFan([isOnCap, percentCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.percent': { kind: CapabilityKind.Number, number: 25 },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const slider = screen.getByRole('slider', { name: 'Fan speed' })
    slider.focus()
    await user.keyboard('{ArrowRight}')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-fan', {
        deviceType: CanonicalDeviceType.Fan,
        values: [{ key: 'fan.percent', kind: CapabilityKind.Number, numberValue: 26 }],
      })
    })
  })

  it('disabled: the speed slider is disabled when the fan is off', () => {
    const device = canonicalFan([isOnCap, percentCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'fan.percent': { kind: CapabilityKind.Number, number: 25 },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('slider', { name: 'Fan speed' })).toBeDisabled()
  })

  it('disabled: the speed slider is disabled when canControl is false', () => {
    const device = canonicalFan([isOnCap, percentCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.percent': { kind: CapabilityKind.Number, number: 25 },
    })
    render(<FanDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
    expect(screen.getByRole('slider', { name: 'Fan speed' })).toBeDisabled()
  })

  it('disabled: the speed slider is disabled when descriptor controllable:false (even with canControl true)', () => {
    const device = canonicalFan([isOnCap, { ...percentCap, controllable: false }], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.percent': { kind: CapabilityKind.Number, number: 25 },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('slider', { name: 'Fan speed' })).toBeDisabled()
  })
})

const directionCap: CapabilityAvailability = {
  key: 'fan.direction',
  kind: CapabilityKind.Enum,
  controllable: true,
  label: 'Direction',
  allowedTokens: ['forward', 'reverse'],
}

describe('FanDeviceControl (fan.direction — Phase E)', () => {
  it('absence: direction control is NOT in the DOM when the descriptor omits fan.direction', () => {
    const device = canonicalFan([isOnCap, fanModeCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.fanMode': { kind: CapabilityKind.Enum, text: 'medium' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('fan-direction-options')).toBeNull()
  })

  it('presence: direction chip group renders when descriptor includes fan.direction', () => {
    const device = canonicalFan([isOnCap, directionCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.direction': { kind: CapabilityKind.Enum, text: 'forward' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('fan-direction-options')).toBeInTheDocument()
  })

  it('chip rendering: forward and reverse chips appear with friendly labels', () => {
    const device = canonicalFan([isOnCap, directionCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.direction': { kind: CapabilityKind.Enum, text: 'forward' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('button', { name: 'Forward' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Reverse' })).toBeInTheDocument()
  })

  it('active chip: the canonical direction token is highlighted (filled primary)', () => {
    const device = canonicalFan([isOnCap, directionCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.direction': { kind: CapabilityKind.Enum, text: 'reverse' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('button', { name: 'Reverse' })).toHaveClass('MuiChip-filled')
    expect(screen.getByRole('button', { name: 'Reverse' })).toHaveClass('MuiChip-colorPrimary')
    expect(screen.getByRole('button', { name: 'Forward' })).toHaveClass('MuiChip-outlined')
  })

  it('command: clicking a direction chip commits canonicalEnum fan.direction to the canonical endpoint', async () => {
    const user = setupUser()
    const device = canonicalFan([isOnCap, directionCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.direction': { kind: CapabilityKind.Enum, text: 'forward' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: 'Reverse' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-fan', {
        deviceType: CanonicalDeviceType.Fan,
        values: [{ key: 'fan.direction', kind: CapabilityKind.Enum, tokenValue: 'reverse' }],
      })
    })
  })

  it('disabled: direction chips are disabled when the fan is off', () => {
    const device = canonicalFan([isOnCap, directionCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'fan.direction': { kind: CapabilityKind.Enum, text: 'forward' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('button', { name: 'Forward' })).toHaveAttribute('aria-disabled', 'true')
    expect(screen.getByRole('button', { name: 'Reverse' })).toHaveAttribute('aria-disabled', 'true')
  })

  it('disabled: direction chips are disabled when canControl is false', () => {
    const device = canonicalFan([isOnCap, directionCap], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.direction': { kind: CapabilityKind.Enum, text: 'forward' },
    })
    render(<FanDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
    expect(screen.getByRole('button', { name: 'Forward' })).toHaveAttribute('aria-disabled', 'true')
    expect(screen.getByRole('button', { name: 'Reverse' })).toHaveAttribute('aria-disabled', 'true')
  })

  it('disabled: direction chips are disabled when descriptor controllable:false (even with canControl true)', () => {
    const device = canonicalFan([isOnCap, { ...directionCap, controllable: false }], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.direction': { kind: CapabilityKind.Enum, text: 'forward' },
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('button', { name: 'Forward' })).toHaveAttribute('aria-disabled', 'true')
    expect(screen.getByRole('button', { name: 'Reverse' })).toHaveAttribute('aria-disabled', 'true')
  })
})

describe('FanDeviceControl speed the fan has not reported', () => {
  it('reads "—", never the range minimum, while the thumb rests at the minimum', () => {
    const device = canonicalFan([isOnCap, { ...percentCap, min: 10 }], {
      'fan.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'fan.percent': null,
    })
    render(<FanDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByTestId('fan-percent-value')).toHaveTextContent('—')
    expect(screen.getByRole('slider', { name: 'Fan speed' })).toHaveValue('10')
  })
})
