import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { SirenDeviceControl } from './SirenDeviceControl'
import type { TypedSirenDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'

const baseMockDevice: TypedSirenDevice = {
  id: 'test-siren',
  deviceType: 'Siren',
  sourceId: 'src-siren-1',
  friendlyName: 'Test Siren',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-09T10:00:00Z',
  lastSeenAtUtc: '2026-06-09T10:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-siren',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  features: { isOn: false },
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

const isOnCap: CapabilityAvailability = {
  key: 'siren.isOn',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'Is on',
}

const toneCap: CapabilityAvailability = {
  key: 'siren.tone',
  kind: CapabilityKind.OpenEnum,
  controllable: true,
  label: 'Tone',
  allowedTokens: ['1', '2', '3'],
}

const volumeCap: CapabilityAvailability = {
  key: 'siren.volume',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Volume',
  min: 0,
  max: 100,
}

const durationCap: CapabilityAvailability = {
  key: 'siren.duration',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Duration',
  min: 0,
  max: 86400,
}

const strobeCap: CapabilityAvailability = {
  key: 'siren.strobe',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'Strobe',
}

function canonicalSiren(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedSirenDevice {
  return { ...baseMockDevice, availabilityDescriptor: { deviceType: 'Siren', capabilities }, canonicalState }
}

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

describe('SirenDeviceControl (compact)', () => {
  it('shows Active text and icon when alarm is on', () => {
    const device = canonicalSiren([isOnCap], { 'siren.isOn': { kind: CapabilityKind.Toggle, toggle: true } })
    render(<SirenDeviceControl device={device} canControl compact />, { wrapper: createWrapper() })
    expect(screen.getByText('Active')).toBeInTheDocument()
  })

  it('shows Inactive text when alarm is off', () => {
    const device = canonicalSiren([isOnCap], { 'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false } })
    render(<SirenDeviceControl device={device} canControl compact />, { wrapper: createWrapper() })
    expect(screen.getByText('Inactive')).toBeInTheDocument()
  })
})

describe('SirenDeviceControl (siren.isOn)', () => {
  it('switch reflects the canonical isOn toggle', () => {
    const device = canonicalSiren([isOnCap], { 'siren.isOn': { kind: CapabilityKind.Toggle, toggle: true } })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('switch')).toBeChecked()
  })

  it('commits a canonical siren.isOn Toggle when clicking the switch', async () => {
    const user = setupUser()
    const device = canonicalSiren([isOnCap], { 'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false } })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('switch'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-siren', {
        deviceType: CanonicalDeviceType.Siren,
        values: [{ key: 'siren.isOn', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('switch is disabled when canControl is false', () => {
    const device = canonicalSiren([isOnCap], { 'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false } })
    render(<SirenDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
    expect(screen.getByRole('switch')).toBeDisabled()
  })
})

describe('SirenDeviceControl (siren.tone — OpenEnum)', () => {
  it('tone dropdown is present when the descriptor declares siren.tone', () => {
    const device = canonicalSiren([isOnCap, toneCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'siren.tone': { kind: CapabilityKind.OpenEnum, text: '2' },
    })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Tone')).toBeInTheDocument()
    expect(screen.getByRole('combobox')).toBeInTheDocument()
  })

  it('tone dropdown is absent when siren.tone is not in the descriptor', () => {
    const device = canonicalSiren([isOnCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByText('Tone')).toBeNull()
    expect(screen.queryByRole('combobox')).toBeNull()
  })

  it('selecting a tone commits a canonical siren.tone OpenEnum command', async () => {
    const user = setupUser()
    const device = canonicalSiren([isOnCap, toneCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'siren.tone': null,
    })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: '3' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-siren', {
        deviceType: CanonicalDeviceType.Siren,
        values: [{ key: 'siren.tone', kind: CapabilityKind.OpenEnum, textValue: '3' }],
      })
    })
  })

  it('tone dropdown is disabled when canControl is false', () => {
    const device = canonicalSiren([isOnCap, toneCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'siren.tone': { kind: CapabilityKind.OpenEnum, text: '1' },
    })
    render(<SirenDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
    expect(screen.getByRole('combobox')).toHaveAttribute('aria-disabled', 'true')
  })

  it('tone dropdown options show humanized labels (formatCanonicalToken) not raw tokens', async () => {
    const humanToneCap: CapabilityAvailability = {
      key: 'siren.tone',
      kind: CapabilityKind.OpenEnum,
      controllable: true,
      label: 'Tone',
      allowedTokens: ['burglar', 'fire', 'chime', 'doorbell'],
    }
    const user = setupUser()
    const device = canonicalSiren([isOnCap, humanToneCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'siren.tone': null,
    })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    await user.click(screen.getByRole('combobox'))
    expect(screen.getByRole('option', { name: 'Burglar' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Fire' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Chime' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Doorbell' })).toBeInTheDocument()
  })

  it('tone dropdown is disabled when descriptor controllable:false (even with canControl true)', () => {
    const device = canonicalSiren([isOnCap, { ...toneCap, controllable: false }], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'siren.tone': { kind: CapabilityKind.OpenEnum, text: '1' },
    })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('combobox')).toHaveAttribute('aria-disabled', 'true')
  })
})

describe('SirenDeviceControl (siren.volume — Number)', () => {
  it('volume slider is present when the descriptor declares siren.volume', () => {
    const device = canonicalSiren([isOnCap, volumeCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'siren.volume': { kind: CapabilityKind.Number, number: 75 },
    })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('volume-slider')).toBeInTheDocument()
  })

  it('volume slider is absent when siren.volume is not in the descriptor', () => {
    const device = canonicalSiren([isOnCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('volume-slider')).toBeNull()
  })
})

describe('SirenDeviceControl (siren.duration — Number)', () => {
  it('duration input is present when the descriptor declares siren.duration', () => {
    const device = canonicalSiren([isOnCap, durationCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'siren.duration': { kind: CapabilityKind.Number, number: 30 },
    })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('duration-input')).toBeInTheDocument()
  })

  it('duration input is absent when siren.duration is not in the descriptor', () => {
    const device = canonicalSiren([isOnCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('duration-input')).toBeNull()
  })

  it('commits a canonical siren.duration Number command when changing duration', async () => {
    const user = setupUser()
    const device = canonicalSiren([isOnCap, durationCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'siren.duration': null,
    })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    const input = screen.getByLabelText('Duration')
    await user.type(input, '5')

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-siren', {
        deviceType: CanonicalDeviceType.Siren,
        values: [{ key: 'siren.duration', kind: CapabilityKind.Number, numberValue: 5 }],
      })
    })
  })

  it('duration input is disabled when canControl is false', () => {
    const device = canonicalSiren([isOnCap, durationCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'siren.duration': { kind: CapabilityKind.Number, number: 0 },
    })
    render(<SirenDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
    expect(screen.getByLabelText('Duration')).toBeDisabled()
  })
})

describe('SirenDeviceControl (siren.strobe — Toggle)', () => {
  it('strobe switch is absent when the descriptor does not declare siren.strobe', () => {
    const device = canonicalSiren([isOnCap], { 'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false } })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('strobe-switch')).not.toBeInTheDocument()
  })

  it('strobe switch reflects the canonical strobe toggle when declared', () => {
    const device = canonicalSiren([isOnCap, strobeCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'siren.strobe': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const strobeSwitch = screen.getByTestId('strobe-switch').querySelector('input')
    expect(strobeSwitch).toBeChecked()
  })

  it('commits a canonical siren.strobe Toggle when clicking the strobe switch', async () => {
    const user = setupUser()
    const device = canonicalSiren([isOnCap, strobeCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: true },
      'siren.strobe': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByTestId('strobe-switch').querySelector('input')!)

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-siren', {
        deviceType: CanonicalDeviceType.Siren,
        values: [{ key: 'siren.strobe', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('strobe switch is disabled when canControl is false', () => {
    const device = canonicalSiren([isOnCap, strobeCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'siren.strobe': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<SirenDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
    expect(screen.getByTestId('strobe-switch').querySelector('input')).toBeDisabled()
  })

  it('strobe switch has a real boolean checked state (never null/undefined)', () => {
    const device = canonicalSiren([isOnCap, strobeCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'siren.strobe': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const input = screen.getByTestId('strobe-switch').querySelector('input')
    expect(input).not.toBeNull()
    expect(input?.checked).toBe(false)
  })

  it('strobe switch de-alarms (default color) when siren is inactive', () => {
    const device = canonicalSiren([isOnCap, strobeCap], {
      'siren.isOn': { kind: CapabilityKind.Toggle, toggle: false },
      'siren.strobe': { kind: CapabilityKind.Toggle, toggle: false },
    })
    const { container } = render(<SirenDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const strobeSwitch = container.querySelector('[data-testid="strobe-switch"]')
    expect(strobeSwitch?.querySelector('.MuiSwitch-colorError')).toBeNull()
  })
})
