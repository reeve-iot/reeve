import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { WaterHeaterDeviceControl } from './WaterHeaterDeviceControl'
import type { TypedWaterHeaterDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'

const isOnCap: CapabilityAvailability = {
  key: 'waterheater.isOn',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'Is on',
}

const currentTempCap: CapabilityAvailability = {
  key: 'waterheater.currentTemperature',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Current Temperature',
  unit: 'celsius',
  min: 0,
  max: 100,
  step: null,
}

const targetTempCap: CapabilityAvailability = {
  key: 'waterheater.targetTemperature',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Target Temperature',
  unit: 'celsius',
  min: 30,
  max: 80,
  step: 0.5,
}

const modeCap: CapabilityAvailability = {
  key: 'waterheater.mode',
  kind: CapabilityKind.OpenEnum,
  controllable: true,
  label: 'Mode',
  allowedTokens: ['off', 'eco', 'heat_pump', 'performance'],
}

const awayModeCap: CapabilityAvailability = {
  key: 'waterheater.awayMode',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'Away Mode',
}

const baseMockDevice: TypedWaterHeaterDevice = {
  id: 'test-waterheater',
  deviceType: 'WaterHeater',
  sourceId: 'src-1',
  friendlyName: 'Test Water Heater',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-10T12:00:00Z',
  lastSeenAtUtc: '2026-06-10T12:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-waterheater',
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
): TypedWaterHeaterDevice {
  return {
    ...baseMockDevice,
    availabilityDescriptor: { deviceType: 'WaterHeater', capabilities },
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

describe('WaterHeaterDeviceControl — compact view', () => {
  it('shows the current temperature when on and currentTemperature is present', () => {
    const device = mkDevice(
      [isOnCap, currentTempCap],
      {
        'waterheater.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'waterheater.currentTemperature': { kind: CapabilityKind.Number, number: 48.5 },
      },
    )
    render(<WaterHeaterDeviceControl device={device} canControl compact />, { wrapper: createWrapper() })
    expect(screen.getByText('48.5 °C')).toBeInTheDocument()
  })

  it('shows "Off" when off', () => {
    const device = mkDevice(
      [isOnCap],
      { 'waterheater.isOn': { kind: CapabilityKind.Toggle, toggle: false } },
    )
    render(<WaterHeaterDeviceControl device={device} canControl compact />, { wrapper: createWrapper() })
    expect(screen.getByText('Off')).toBeInTheDocument()
  })
})

describe('WaterHeaterDeviceControl — power toggle', () => {
  it('sends canonical waterheater.isOn Toggle (false→true) when clicked', async () => {
    const user = setupUser()
    const device = mkDevice(
      [isOnCap],
      { 'waterheater.isOn': { kind: CapabilityKind.Toggle, toggle: false } },
    )
    render(<WaterHeaterDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('switch'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-waterheater', {
        deviceType: CanonicalDeviceType.WaterHeater,
        values: [{ key: 'waterheater.isOn', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('switch is disabled when isOn descriptor controllable:false (even with canControl true)', () => {
    const device = mkDevice(
      [{ ...isOnCap, controllable: false }],
      { 'waterheater.isOn': { kind: CapabilityKind.Toggle, toggle: true } },
    )
    render(<WaterHeaterDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getAllByRole('switch')[0]).toBeDisabled()
  })
})

describe('WaterHeaterDeviceControl — currentTemperature badge', () => {
  it('renders the badge when descriptor includes waterheater.currentTemperature', () => {
    const device = mkDevice(
      [isOnCap, currentTempCap],
      {
        'waterheater.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'waterheater.currentTemperature': { kind: CapabilityKind.Number, number: 52 },
      },
    )
    render(<WaterHeaterDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('current-temperature-badge')).toHaveTextContent('52 °C')
  })

  it('badge is NOT in the DOM when descriptor omits waterheater.currentTemperature', () => {
    const device = mkDevice(
      [isOnCap],
      { 'waterheater.isOn': { kind: CapabilityKind.Toggle, toggle: true } },
    )
    render(<WaterHeaterDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('current-temperature-badge')).toBeNull()
  })
})

describe('WaterHeaterDeviceControl — targetTemperature slider', () => {
  it('slider is present when descriptor includes writable waterheater.targetTemperature', () => {
    const device = mkDevice(
      [isOnCap, targetTempCap],
      {
        'waterheater.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'waterheater.targetTemperature': { kind: CapabilityKind.Number, number: 60 },
      },
    )
    render(<WaterHeaterDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('target-temperature-slider')).toBeInTheDocument()
  })

  it('slider is NOT in the DOM when targetTemperature descriptor is read-only (controllable:false)', () => {
    const device = mkDevice(
      [isOnCap, { ...targetTempCap, controllable: false }],
      {
        'waterheater.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'waterheater.targetTemperature': { kind: CapabilityKind.Number, number: 60 },
      },
    )
    render(<WaterHeaterDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('target-temperature-slider')).toBeNull()
  })
})

describe('WaterHeaterDeviceControl — waterheater.mode OpenEnum dropdown', () => {
  it('renders the mode select when descriptor includes waterheater.mode with tokens', () => {
    const device = mkDevice(
      [isOnCap, modeCap],
      {
        'waterheater.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'waterheater.mode': { kind: CapabilityKind.OpenEnum, text: 'eco' },
      },
    )
    render(<WaterHeaterDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('waterheater-mode-select')).toBeInTheDocument()
  })

  it('choosing a mode commits a canonical waterheater.mode OpenEnum command', async () => {
    const user = setupUser()
    const device = mkDevice(
      [isOnCap, modeCap],
      {
        'waterheater.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'waterheater.mode': { kind: CapabilityKind.OpenEnum, text: 'eco' },
      },
    )
    render(<WaterHeaterDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: 'Heat pump' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-waterheater', {
        deviceType: CanonicalDeviceType.WaterHeater,
        values: [{ key: 'waterheater.mode', kind: CapabilityKind.OpenEnum, textValue: 'heat_pump' }],
      })
    })
  })
})

describe('WaterHeaterDeviceControl — waterheater.awayMode toggle', () => {
  it('renders the away switch when descriptor includes waterheater.awayMode', () => {
    const device = mkDevice(
      [isOnCap, awayModeCap],
      {
        'waterheater.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'waterheater.awayMode': { kind: CapabilityKind.Toggle, toggle: false },
      },
    )
    render(<WaterHeaterDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('waterheater-away-switch')).toBeInTheDocument()
  })

  it('away switch is NOT in the DOM when descriptor omits waterheater.awayMode', () => {
    const device = mkDevice(
      [isOnCap],
      { 'waterheater.isOn': { kind: CapabilityKind.Toggle, toggle: true } },
    )
    render(<WaterHeaterDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('waterheater-away-switch')).toBeNull()
  })

  it('toggling away mode commits a canonical waterheater.awayMode Toggle command', async () => {
    const user = setupUser()
    const device = mkDevice(
      [isOnCap, awayModeCap],
      {
        'waterheater.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'waterheater.awayMode': { kind: CapabilityKind.Toggle, toggle: false },
      },
    )
    render(<WaterHeaterDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByTestId('waterheater-away-switch').querySelector('input')!)

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-waterheater', {
        deviceType: CanonicalDeviceType.WaterHeater,
        values: [{ key: 'waterheater.awayMode', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })
})
