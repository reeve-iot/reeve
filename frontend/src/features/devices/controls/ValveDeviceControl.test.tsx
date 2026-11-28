import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { ValveDeviceControl } from './ValveDeviceControl'
import type { TypedValveDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'

const mockDevice: TypedValveDevice = {
  id: 'test-valve',
  deviceType: 'Valve',
  sourceId: 'src-v1',
  friendlyName: 'Garden Tap',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-06-09T10:00:00Z',
  lastSeenAtUtc: '2026-06-09T10:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-valve',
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

function renderControl(
  overrides: { isOpen?: boolean; state?: string | null; batteryLow?: boolean | null } = {},
  props: { canControl?: boolean; compact?: boolean } = {},
) {
  const isOpen = overrides.isOpen ?? false
  const batteryLow = overrides.batteryLow === undefined ? null : overrides.batteryLow

  const capabilities: CapabilityAvailability[] = [
    { key: 'valve.isOpen', kind: CapabilityKind.Toggle, controllable: true, label: 'Is Open' },
  ]
  if (overrides.state !== undefined) {
    capabilities.push({
      key: 'valve.state',
      kind: CapabilityKind.Enum,
      controllable: false,
      label: 'Valve State',
      allowedTokens: ['opening', 'closing', 'stopped'],
    })
  }
  if (batteryLow !== undefined) {
    capabilities.push({ key: 'valve.batteryLow', kind: CapabilityKind.Toggle, controllable: false, label: 'Battery Low' })
  }

  const canonicalState: Record<string, CanonicalCapabilityStateValue | null> = {
    'valve.isOpen': { kind: CapabilityKind.Toggle, toggle: isOpen },
  }
  if (overrides.state !== undefined && overrides.state !== null) {
    canonicalState['valve.state'] = { kind: CapabilityKind.Enum, text: overrides.state }
  }
  if (batteryLow !== null && batteryLow !== undefined) {
    canonicalState['valve.batteryLow'] = { kind: CapabilityKind.Toggle, toggle: batteryLow }
  }

  const device: TypedValveDevice = {
    ...mockDevice,
    availabilityDescriptor: { deviceType: 'Valve', capabilities },
    canonicalState,
  }

  return render(
    <ValveDeviceControl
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

describe('ValveDeviceControl', () => {
  describe('compact view', () => {
    it('renders closed state when isOpen=false', () => {
      renderControl({ isOpen: false }, { compact: true })
      expect(screen.getByText('Closed')).toBeInTheDocument()
    })

    it('renders open state when isOpen=true', () => {
      renderControl({ isOpen: true }, { compact: true })
      expect(screen.getByText('Open')).toBeInTheDocument()
    })

    it('shows moving state label when valve is actively moving (opening/closing)', () => {
      renderControl({ isOpen: false, state: 'opening' }, { compact: true })
      expect(screen.getByText('Opening')).toBeInTheDocument()
    })
  })

  describe('full view', () => {
    it('renders Closed status label when closed', () => {
      renderControl({ isOpen: false })
      expect(screen.getByText('Closed')).toBeInTheDocument()
    })

    it('renders Open status label when open', () => {
      renderControl({ isOpen: true })
      expect(screen.getAllByText('Open').length).toBeGreaterThan(0)
    })

    it('open valve with valve.state=stopped shows "Open" not "Stopped"', () => {
      renderControl({ isOpen: true, state: 'stopped' })
      const openLabels = screen.getAllByText('Open')
      expect(openLabels.length).toBeGreaterThan(0)
      expect(screen.queryByRole('heading', { name: /stopped/i })).toBeNull()
    })

    it('shows Battery Low chip when batteryLow=true', () => {
      renderControl({ isOpen: false, batteryLow: true })
      expect(screen.getByText('Battery low')).toBeInTheDocument()
    })

    it('does NOT show Battery Low chip when batteryLow=false', () => {
      renderControl({ isOpen: false, batteryLow: false })
      expect(screen.queryByText('Battery low')).toBeNull()
    })

    it('disables Open button when already open', () => {
      renderControl({ isOpen: true })
      expect(screen.getByRole('button', { name: /^open$/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /^close$/i })).not.toBeDisabled()
    })

    it('disables Close button when already closed', () => {
      renderControl({ isOpen: false })
      expect(screen.getByRole('button', { name: /^close$/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /^open$/i })).not.toBeDisabled()
    })

    it('disables both buttons when canControl=false', () => {
      renderControl({ isOpen: false }, { canControl: false })
      expect(screen.getByRole('button', { name: /^open$/i })).toBeDisabled()
    })
  })
})

const isOpenCap: CapabilityAvailability = {
  key: 'valve.isOpen',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'Is Open',
}

function canonicalValve(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedValveDevice {
  return {
    ...mockDevice,
    availabilityDescriptor: { deviceType: 'Valve', capabilities },
    canonicalState,
  }
}

describe('ValveDeviceControl (canonical command emission)', () => {
  it('clicking Open commits valve.isOpen=true with CanonicalDeviceType.Valve', async () => {
    const user = setupUser()
    const device = canonicalValve([isOpenCap], {
      'valve.isOpen': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<ValveDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: /^open$/i }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-valve', {
        deviceType: CanonicalDeviceType.Valve,
        values: [{ key: 'valve.isOpen', kind: CapabilityKind.Toggle, boolValue: true }],
      })
    })
  })

  it('clicking Close commits valve.isOpen=false with CanonicalDeviceType.Valve', async () => {
    const user = setupUser()
    const device = canonicalValve([isOpenCap], {
      'valve.isOpen': { kind: CapabilityKind.Toggle, toggle: true },
    })
    render(<ValveDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: /^close$/i }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-valve', {
        deviceType: CanonicalDeviceType.Valve,
        values: [{ key: 'valve.isOpen', kind: CapabilityKind.Toggle, boolValue: false }],
      })
    })
  })

  it('controllability: valve.isOpen controllable:false disables both buttons even with canControl=true', () => {
    const device = canonicalValve([{ ...isOpenCap, controllable: false }], {
      'valve.isOpen': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<ValveDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.getByRole('button', { name: /^open$/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /^close$/i })).toBeDisabled()
  })

  it('status leads with Open when isOpen=true regardless of valve.state motion enum', () => {
    const device = canonicalValve(
      [isOpenCap, { key: 'valve.state', kind: CapabilityKind.Enum, controllable: false, label: 'Valve State', allowedTokens: ['opening', 'closing', 'stopped'] }],
      {
        'valve.isOpen': { kind: CapabilityKind.Toggle, toggle: true },
        'valve.state': { kind: CapabilityKind.Enum, text: 'stopped' },
      },
    )
    render(<ValveDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    const h6 = document.querySelector('h6, [class*="h6"]')
    expect(h6?.textContent).toBe('Open')
  })

  it('status shows Opening when valve is actively moving', () => {
    const device = canonicalValve(
      [isOpenCap, { key: 'valve.state', kind: CapabilityKind.Enum, controllable: false, label: 'Valve State', allowedTokens: ['opening', 'closing', 'stopped'] }],
      {
        'valve.isOpen': { kind: CapabilityKind.Toggle, toggle: false },
        'valve.state': { kind: CapabilityKind.Enum, text: 'opening' },
      },
    )
    render(<ValveDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Opening')).toBeInTheDocument()
  })

  it('absence: battery low chip not rendered when descriptor omits valve.batteryLow', () => {
    const device = canonicalValve([isOpenCap], {
      'valve.isOpen': { kind: CapabilityKind.Toggle, toggle: false },
    })
    render(<ValveDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.queryByText('Battery low')).toBeNull()
  })
})
