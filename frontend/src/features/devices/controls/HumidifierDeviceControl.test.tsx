import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { HumidifierDeviceControl } from './HumidifierDeviceControl'
import type { TypedHumidifierDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'

const isOnCap: CapabilityAvailability = {
  key: 'humidifier.isOn',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'Is on',
}

const currentHumidityCap: CapabilityAvailability = {
  key: 'humidifier.currentHumidity',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Current Humidity',
  unit: '%',
  min: 0,
  max: 100,
  step: null,
}

const targetHumidityCap: CapabilityAvailability = {
  key: 'humidifier.targetHumidity',
  kind: CapabilityKind.Number,
  controllable: true,
  label: 'Target Humidity',
  unit: '%',
  min: 30,
  max: 90,
  step: 1,
}

const modeCap: CapabilityAvailability = {
  key: 'humidifier.mode',
  kind: CapabilityKind.OpenEnum,
  controllable: true,
  label: 'Mode',
  allowedTokens: ['auto', 'sleep', 'boost'],
}

const deviceClassCap: CapabilityAvailability = {
  key: 'humidifier.deviceClass',
  kind: CapabilityKind.Enum,
  controllable: false,
  label: 'Device Class',
  allowedTokens: ['humidifier', 'dehumidifier'],
}

const baseMockDevice: TypedHumidifierDevice = {
  id: 'test-humidifier',
  deviceType: 'Humidifier',
  sourceId: 'src-1',
  friendlyName: 'Test Humidifier',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-09T12:00:00Z',
  lastSeenAtUtc: '2026-06-09T12:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-humidifier',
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
): TypedHumidifierDevice {
  return {
    ...baseMockDevice,
    availabilityDescriptor: { deviceType: 'Humidifier', capabilities },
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

describe('HumidifierDeviceControl — compact view', () => {
  it('shows the current humidity percentage when on and currentHumidity is present', () => {
    const device = mkDevice(
      [isOnCap, currentHumidityCap],
      {
        'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'humidifier.currentHumidity': { kind: CapabilityKind.Number, number: 55.3 },
      },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('55 %')).toBeInTheDocument()
  })

  it('shows "On" when on but currentHumidity is absent from descriptor', () => {
    const device = mkDevice(
      [isOnCap],
      { 'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true } },
    )
    render(<HumidifierDeviceControl device={device} canControl compact />, { wrapper: createWrapper() })
    expect(screen.getByText('On')).toBeInTheDocument()
  })

  it('shows "Off" when off', () => {
    const device = mkDevice(
      [isOnCap],
      { 'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: false } },
    )
    render(<HumidifierDeviceControl device={device} canControl compact />, { wrapper: createWrapper() })
    expect(screen.getByText('Off')).toBeInTheDocument()
  })
})

describe('HumidifierDeviceControl — full view status', () => {
  it('shows "Running" when on', () => {
    const device = mkDevice(
      [isOnCap],
      { 'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true } },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Running')).toBeInTheDocument()
  })

  it('shows "Stopped" when off', () => {
    const device = mkDevice(
      [isOnCap],
      { 'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: false } },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Stopped')).toBeInTheDocument()
  })
})

describe('HumidifierDeviceControl — power toggle', () => {
  it('sends canonical humidifier.isOn Toggle (false→true) when clicked', async () => {
    const user = setupUser()
    const device = mkDevice(
      [isOnCap],
      { 'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: false } },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('switch'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-humidifier', {
        deviceType: CanonicalDeviceType.Humidifier,
        values: [{ key: 'humidifier.isOn', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('sends canonical humidifier.isOn Toggle (true→false) when clicked', async () => {
    const user = setupUser()
    const device = mkDevice(
      [isOnCap],
      { 'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true } },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('switch'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-humidifier', {
        deviceType: CanonicalDeviceType.Humidifier,
        values: [{ key: 'humidifier.isOn', kind: CapabilityKind.Toggle, boolValue: false }],
      })
    })
  })

  it('switch is disabled when canControl is false', () => {
    const device = mkDevice(
      [isOnCap],
      { 'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true } },
    )
    render(<HumidifierDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
    expect(screen.getByRole('switch')).toBeDisabled()
  })

  it('switch is disabled when isOn descriptor controllable:false (even with canControl true)', () => {
    const device = mkDevice(
      [{ ...isOnCap, controllable: false }],
      { 'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true } },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('switch')).toBeDisabled()
  })
})

describe('HumidifierDeviceControl — currentHumidity badge', () => {
  it('renders the badge when descriptor includes humidifier.currentHumidity', () => {
    const device = mkDevice(
      [isOnCap, currentHumidityCap],
      {
        'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'humidifier.currentHumidity': { kind: CapabilityKind.Number, number: 62 },
      },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('current-humidity-badge')).toBeInTheDocument()
    expect(screen.getByTestId('current-humidity-badge')).toHaveTextContent('62 %')
  })

  it('badge is NOT in the DOM when descriptor omits humidifier.currentHumidity', () => {
    const device = mkDevice(
      [isOnCap],
      { 'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true } },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('current-humidity-badge')).toBeNull()
  })
})

describe('HumidifierDeviceControl — targetHumidity slider', () => {
  it('slider is present when descriptor includes writable humidifier.targetHumidity', () => {
    const device = mkDevice(
      [isOnCap, targetHumidityCap],
      {
        'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'humidifier.targetHumidity': { kind: CapabilityKind.Number, number: 60 },
      },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('target-humidity-slider')).toBeInTheDocument()
  })

  it('slider is NOT in the DOM when descriptor omits humidifier.targetHumidity', () => {
    const device = mkDevice(
      [isOnCap],
      { 'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true } },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('target-humidity-slider')).toBeNull()
  })

  it('slider is NOT in the DOM when targetHumidity descriptor is read-only (controllable:false)', () => {
    const device = mkDevice(
      [isOnCap, { ...targetHumidityCap, controllable: false }],
      {
        'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'humidifier.targetHumidity': { kind: CapabilityKind.Number, number: 60 },
      },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('target-humidity-slider')).toBeNull()
  })

  it('slider is disabled when canControl is false', () => {
    const device = mkDevice(
      [isOnCap, targetHumidityCap],
      {
        'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'humidifier.targetHumidity': { kind: CapabilityKind.Number, number: 60 },
      },
    )
    render(<HumidifierDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
    const slider = screen.getByTestId('target-humidity-slider')
    const input = slider.querySelector('input')
    expect(input).toBeDisabled()
  })
})

describe('HumidifierDeviceControl — humidifier.mode OpenEnum dropdown', () => {
  it('renders the mode select when descriptor includes humidifier.mode with tokens', () => {
    const device = mkDevice(
      [isOnCap, modeCap],
      {
        'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'humidifier.mode': { kind: CapabilityKind.OpenEnum, text: 'sleep' },
      },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByTestId('humidifier-mode-select')).toBeInTheDocument()
  })

  it('mode select is NOT in the DOM when descriptor omits humidifier.mode', () => {
    const device = mkDevice(
      [isOnCap],
      { 'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true } },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByTestId('humidifier-mode-select')).toBeNull()
  })

  it('mode select is disabled when the humidifier is off', () => {
    const device = mkDevice(
      [isOnCap, modeCap],
      {
        'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: false },
        'humidifier.mode': { kind: CapabilityKind.OpenEnum, text: 'auto' },
      },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const select = screen.getByTestId('humidifier-mode-select')
    const input = select.querySelector('input')
    expect(input).toBeDisabled()
  })

  it('mode select is disabled when canControl is false', () => {
    const device = mkDevice(
      [isOnCap, modeCap],
      {
        'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'humidifier.mode': { kind: CapabilityKind.OpenEnum, text: 'auto' },
      },
    )
    render(<HumidifierDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
    const select = screen.getByTestId('humidifier-mode-select')
    const input = select.querySelector('input')
    expect(input).toBeDisabled()
  })

  it('mode select is disabled when descriptor controllable:false (even with canControl true)', () => {
    const device = mkDevice(
      [isOnCap, { ...modeCap, controllable: false }],
      {
        'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'humidifier.mode': { kind: CapabilityKind.OpenEnum, text: 'auto' },
      },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const select = screen.getByTestId('humidifier-mode-select')
    const input = select.querySelector('input')
    expect(input).toBeDisabled()
  })

  it('choosing a mode commits a canonical humidifier.mode OpenEnum command', async () => {
    const user = setupUser()
    const device = mkDevice(
      [isOnCap, modeCap],
      {
        'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'humidifier.mode': { kind: CapabilityKind.OpenEnum, text: 'auto' },
      },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: 'Boost' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-humidifier', {
        deviceType: CanonicalDeviceType.Humidifier,
        values: [{ key: 'humidifier.mode', kind: CapabilityKind.OpenEnum, textValue: 'boost' }],
      })
    })
  })
})

describe('HumidifierDeviceControl — deviceClass badge', () => {
  it('renders the deviceClass chip when descriptor includes humidifier.deviceClass with a value', () => {
    const device = mkDevice(
      [isOnCap, deviceClassCap],
      {
        'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'humidifier.deviceClass': { kind: CapabilityKind.Enum, text: 'dehumidifier' },
      },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Dehumidifier')).toBeInTheDocument()
  })

  it('deviceClass chip is NOT in the DOM when descriptor omits humidifier.deviceClass', () => {
    const device = mkDevice(
      [isOnCap],
      { 'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true } },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByText('Dehumidifier')).toBeNull()
    expect(screen.queryByText('Humidifier')).toBeNull()
  })

  it('only one instance of the deviceClass chip appears (not duplicated in header + body)', () => {
    const device = mkDevice(
      [isOnCap, deviceClassCap],
      {
        'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'humidifier.deviceClass': { kind: CapabilityKind.Enum, text: 'dehumidifier' },
      },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getAllByText('Dehumidifier')).toHaveLength(1)
  })

  it('mode dropdown shows humanized labels (formatCanonicalToken), not raw lowercase', async () => {
    const user = setupUser()
    const device = mkDevice(
      [isOnCap, modeCap],
      {
        'humidifier.isOn': { kind: CapabilityKind.Toggle, toggle: true },
        'humidifier.mode': { kind: CapabilityKind.OpenEnum, text: 'auto' },
      },
    )
    render(<HumidifierDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    await user.click(screen.getByRole('combobox'))
    expect(screen.getByRole('option', { name: 'Auto' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Sleep' })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: 'auto' })).toBeNull()
  })
})
