import { render, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { AirPurifierDeviceControl } from './AirPurifierDeviceControl'
import type { TypedAirPurifierDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'

const baseDevice: TypedAirPurifierDevice = {
  id: 'test-purifier',
  deviceType: 'AirPurifier',
  sourceId: 'src-purifier-1',
  friendlyName: 'Bedroom purifier',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-12-20T10:00:00Z',
  lastSeenAtUtc: '2026-12-20T10:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-purifier',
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

const capabilities: CapabilityAvailability[] = [
  { key: 'airpurifier.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Is on' },
  { key: 'airpurifier.fanMode', kind: CapabilityKind.Enum, controllable: true, label: 'Fan mode', allowedTokens: ['low', 'medium', 'high', 'auto'] },
  { key: 'airpurifier.percent', kind: CapabilityKind.Number, controllable: true, label: 'Speed', min: 0, max: 100, unit: 'percent' },
  { key: 'airpurifier.presetMode', kind: CapabilityKind.OpenEnum, controllable: true, label: 'Preset mode', allowedTokens: ['sleep', 'turbo'] },
  { key: 'airpurifier.pm25', kind: CapabilityKind.Number, controllable: false, label: 'Pm25', unit: 'microgram_per_cubic_meter' },
  { key: 'airpurifier.airQuality', kind: CapabilityKind.Enum, controllable: false, label: 'Air quality', allowedTokens: ['good', 'fair', 'moderate', 'poor', 'very_poor', 'extremely_poor'] },
  { key: 'airpurifier.hepaFilterLife', kind: CapabilityKind.Number, controllable: false, label: 'Hepa filter life', unit: 'percent' },
  { key: 'airpurifier.hepaFilterChange', kind: CapabilityKind.Enum, controllable: false, label: 'Hepa filter change', allowedTokens: ['ok', 'warning', 'critical'] },
  { key: 'airpurifier.carbonFilterLife', kind: CapabilityKind.Number, controllable: false, label: 'Carbon filter life', unit: 'percent' },
  { key: 'airpurifier.command', kind: CapabilityKind.Enum, controllable: true, label: 'Command', allowedTokens: ['reset_hepa_filter', 'reset_carbon_filter'] },
]

const state = (isOn = true): Record<string, CanonicalCapabilityStateValue | null> => ({
  'airpurifier.isOn': { kind: CapabilityKind.Toggle, toggle: isOn },
  'airpurifier.fanMode': { kind: CapabilityKind.Enum, text: 'low' },
  'airpurifier.percent': { kind: CapabilityKind.Number, number: 40 },
  'airpurifier.presetMode': { kind: CapabilityKind.OpenEnum, text: 'sleep' },
  'airpurifier.pm25': { kind: CapabilityKind.Number, number: 8.5 },
  'airpurifier.airQuality': { kind: CapabilityKind.Enum, text: 'good' },
  'airpurifier.hepaFilterLife': { kind: CapabilityKind.Number, number: 72 },
  'airpurifier.hepaFilterChange': { kind: CapabilityKind.Enum, text: 'warning' },
  'airpurifier.carbonFilterLife': { kind: CapabilityKind.Number, number: 90 },
})

function purifier(
  caps: CapabilityAvailability[] = capabilities,
  canonicalState: Record<string, CanonicalCapabilityStateValue | null> = state(),
): TypedAirPurifierDevice {
  return { ...baseDevice, availabilityDescriptor: { deviceType: 'AirPurifier', capabilities: caps }, canonicalState }
}

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

describe('AirPurifierDeviceControl', () => {
  it('turning the power switch off sends airpurifier.isOn false', async () => {
    const user = setupUser()
    render(<AirPurifierDeviceControl device={purifier()} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('switch', { name: 'Turn off' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-purifier', {
        deviceType: CanonicalDeviceType.AirPurifier,
        values: [{ key: 'airpurifier.isOn', kind: CapabilityKind.Toggle, boolValue: false }],
      })
    })
  })

  it('picking a fan mode sends airpurifier.fanMode', async () => {
    const user = setupUser()
    render(<AirPurifierDeviceControl device={purifier()} canControl />, { wrapper: createWrapper() })

    await user.click(within(screen.getByTestId('airpurifier-mode-options')).getByText('High'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-purifier', {
        deviceType: CanonicalDeviceType.AirPurifier,
        values: [{ key: 'airpurifier.fanMode', kind: CapabilityKind.Enum, tokenValue: 'high' }],
      })
    })
  })

  it('picking a preset sends airpurifier.presetMode as an open enum value', async () => {
    const user = setupUser()
    render(<AirPurifierDeviceControl device={purifier()} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: /turbo/i }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-purifier', {
        deviceType: CanonicalDeviceType.AirPurifier,
        values: [{ key: 'airpurifier.presetMode', kind: CapabilityKind.OpenEnum, textValue: 'turbo' }],
      })
    })
  })

  it.each([
    ['HEPA filter', 'reset_hepa_filter'],
    ['Carbon filter', 'reset_carbon_filter'],
  ])('Reset %s sends %s on airpurifier.command', async (name, token) => {
    const user = setupUser()
    render(<AirPurifierDeviceControl device={purifier()} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: `Reset ${name}` }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-purifier', {
        deviceType: CanonicalDeviceType.AirPurifier,
        values: [{ key: 'airpurifier.command', kind: CapabilityKind.Enum, tokenValue: token }],
      })
    })
  })

  it('offers a filter reset only for the verbs the device declares', () => {
    const onlyHepa = capabilities.map((capability) =>
      capability.key === 'airpurifier.command' ? { ...capability, allowedTokens: ['reset_hepa_filter'] } : capability,
    )
    render(<AirPurifierDeviceControl device={purifier(onlyHepa)} canControl />, { wrapper: createWrapper() })

    expect(screen.getByRole('button', { name: 'Reset HEPA filter' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Reset Carbon filter' })).toBeNull()
  })

  it('offers no filter reset without control rights or without the command', () => {
    const { unmount } = render(<AirPurifierDeviceControl device={purifier()} canControl={false} />, { wrapper: createWrapper() })
    expect(screen.queryByRole('button', { name: /Reset/ })).toBeNull()
    unmount()

    const withoutCommand = capabilities.filter((capability) => capability.key !== 'airpurifier.command')
    render(<AirPurifierDeviceControl device={purifier(withoutCommand)} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByRole('button', { name: /Reset/ })).toBeNull()
  })

  it('shows the readings, the filter life and the change indication', () => {
    render(<AirPurifierDeviceControl device={purifier()} canControl />, { wrapper: createWrapper() })

    const readings = screen.getByRole('region', { name: 'Readings' })
    expect(readings).toHaveTextContent('8.5')
    const filters = screen.getByRole('region', { name: 'Filters' })
    expect(filters).toHaveTextContent('HEPA filter')
    expect(filters).toHaveTextContent('72')
    expect(filters).toHaveTextContent('Warning: replace')
    expect(filters).toHaveTextContent('Carbon filter')
  })

  it('compact view reads the power and the air quality', () => {
    render(<AirPurifierDeviceControl device={purifier()} canControl compact />, { wrapper: createWrapper() })

    expect(screen.getByText('On · Good')).toBeInTheDocument()
  })

  it('shows no filters, readings or air quality for a purifier that declares none', () => {
    const fanOnly = capabilities.filter((capability) =>
      ['airpurifier.isOn', 'airpurifier.fanMode', 'airpurifier.percent'].includes(capability.key),
    )
    render(<AirPurifierDeviceControl device={purifier(fanOnly)} canControl />, { wrapper: createWrapper() })

    expect(screen.queryByRole('region', { name: 'Filters' })).toBeNull()
    expect(screen.queryByRole('region', { name: 'Readings' })).toBeNull()
    expect(screen.queryByText(/Air quality/)).toBeNull()
    expect(screen.queryByRole('button', { name: /Reset/ })).toBeNull()
  })

  it('offers a reset for a filter that declares only the reset token', () => {
    const resetOnly = capabilities.filter(
      (capability) => !capability.key.includes('FilterLife') && !capability.key.includes('FilterChange'),
    )
    render(<AirPurifierDeviceControl device={purifier(resetOnly)} canControl />, { wrapper: createWrapper() })

    expect(screen.getByRole('button', { name: 'Reset HEPA filter' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Reset Carbon filter' })).toBeInTheDocument()
  })
})
