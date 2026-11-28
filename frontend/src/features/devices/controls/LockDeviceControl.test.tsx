import { formatCanonicalToken } from './capabilityRendering'
import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { LockDeviceControl } from './LockDeviceControl'
import type { TypedLockDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'

import { apiClient } from '../../../lib/api'

const mockDevice: TypedLockDevice = {
  id: 'test-lock',
  deviceType: 'Lock',
  sourceId: 'src-1',
  friendlyName: 'Front Door',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-03-31T18:00:00Z',
  lastSeenAtUtc: '2026-03-31T18:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-lock',
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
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
  overrides: { lockState?: string; batteryLevel?: number | null; batteryLow?: boolean | null } = {},
  props: { canControl?: boolean; compact?: boolean } = {},
) {
  const lockState = overrides.lockState ?? 'locked'
  const batteryLevel = overrides.batteryLevel === undefined ? 85 : overrides.batteryLevel
  const batteryLow = overrides.batteryLow === undefined ? false : overrides.batteryLow

  const capabilities: CapabilityAvailability[] = [
    { key: 'lock.lockState', kind: CapabilityKind.Enum, controllable: true, label: 'Lock state', allowedTokens: ['locked', 'unlocked', 'jammed', 'unknown'] },
    { key: 'lock.batteryLevel', kind: CapabilityKind.Number, controllable: false, label: 'Battery level', unit: 'percent', min: 0, max: 100 },
    { key: 'lock.batteryLow', kind: CapabilityKind.Toggle, controllable: false, label: 'Battery low' },
  ]
  const canonicalState: Record<string, CanonicalCapabilityStateValue | null> = {
    'lock.lockState': { kind: CapabilityKind.Enum, text: lockState },
    'lock.batteryLevel': batteryLevel === null ? null : { kind: CapabilityKind.Number, number: batteryLevel },
    'lock.batteryLow': batteryLow === null ? null : { kind: CapabilityKind.Toggle, toggle: batteryLow },
  }

  const device: TypedLockDevice = {
    ...mockDevice,
    availabilityDescriptor: { deviceType: 'Lock', capabilities },
    canonicalState,
  }
  return render(
    <LockDeviceControl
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

describe('LockDeviceControl', () => {
  describe('compact view', () => {
    it('renders locked state label', () => {
      renderControl({ lockState: 'locked' }, { compact: true })
      expect(screen.getByText('Locked')).toBeInTheDocument()
    })

    it('renders unlocked state label', () => {
      renderControl({ lockState: 'unlocked' }, { compact: true })
      expect(screen.getByText('Unlocked')).toBeInTheDocument()
    })

    it('renders jammed state label', () => {
      renderControl({ lockState: 'jammed' }, { compact: true })
      expect(screen.getByText('Jammed')).toBeInTheDocument()
    })
  })

  describe('full view', () => {
    it('renders status label', () => {
      renderControl({ lockState: 'locked' })
      expect(screen.getByText('Locked')).toBeInTheDocument()
    })

    it('renders battery level', () => {
      renderControl({ batteryLevel: 42 })
      expect(screen.getByText('42 %')).toBeInTheDocument()
    })

    it('renders battery low color', () => {
      const { container } = renderControl({ batteryLevel: 5, batteryLow: true })
      const chip = container.querySelector('.MuiChip-colorError')
      expect(chip).toBeInTheDocument()
    })

    it('disables Lock button when already locked', () => {
      renderControl({ lockState: 'locked' })
      expect(screen.getByRole('button', { name: /^lock$/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /^unlock$/i })).not.toBeDisabled()
    })

    it('disables Unlock button when already unlocked', () => {
      renderControl({ lockState: 'unlocked' })
      expect(screen.getByRole('button', { name: /^unlock$/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /^lock$/i })).not.toBeDisabled()
    })

    it('disables all buttons when jammed', () => {
      renderControl({ lockState: 'jammed' })
      expect(screen.getByRole('button', { name: /^lock$/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /^unlock$/i })).toBeDisabled()
      expect(screen.getByText(/error state/i)).toBeInTheDocument()
    })

    it('disables buttons when canControl is false', () => {
      renderControl({ lockState: 'locked' }, { canControl: false })
      expect(screen.getByRole('button', { name: /^unlock$/i })).toBeDisabled()
    })
  })
})

const lockStateCap: CapabilityAvailability = {
  key: 'lock.lockState',
  kind: CapabilityKind.Enum,
  controllable: true,
  label: 'Lock state',
  allowedTokens: ['locked', 'unlocked', 'jammed', 'unknown'],
}
const batteryLevelCap: CapabilityAvailability = {
  key: 'lock.batteryLevel',
  kind: CapabilityKind.Number,
  controllable: false,
  label: 'Battery level',
  unit: 'percent',
  min: 0,
  max: 100,
}

function canonicalLock(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedLockDevice {
  return { ...mockDevice, availabilityDescriptor: { deviceType: 'Lock', capabilities }, canonicalState }
}

describe('LockDeviceControl (canonical descriptor rendering)', () => {
  it('drives the status label from the canonical lock-state token', () => {
    const device = canonicalLock([lockStateCap], {
      'lock.lockState': { kind: CapabilityKind.Enum, text: 'unlocked' },
    })
    render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('Unlocked')).toBeInTheDocument()
  })

  it('absence: the battery chip is NOT in the DOM when the descriptor omits lock.batteryLevel', () => {
    const device = canonicalLock([lockStateCap], {
      'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
    })
    render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.queryByText('85 %')).toBeNull()
  })

  it('shows the battery chip from the canonical battery-level value when the descriptor declares it', () => {
    const device = canonicalLock([lockStateCap, batteryLevelCap], {
      'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
      'lock.batteryLevel': { kind: CapabilityKind.Number, number: 42 },
    })
    render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByText('42 %')).toBeInTheDocument()
  })

  it('battery chip has a descriptive aria-label for screen readers', () => {
    const device = canonicalLock([lockStateCap, batteryLevelCap], {
      'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
      'lock.batteryLevel': { kind: CapabilityKind.Number, number: 72 },
    })
    render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByLabelText(/battery: 72\s%/i)).toBeInTheDocument()
  })

  it('controllability: lock.lockState controllable:false disables both buttons even with canControl true', () => {
    const device = canonicalLock([{ ...lockStateCap, controllable: false }], {
      'lock.lockState': { kind: CapabilityKind.Enum, text: 'unlocked' },
    })
    render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
    expect(screen.getByRole('button', { name: /^lock$/i })).toBeDisabled()
  })

  it('interaction: clicking Lock commits the canonical lock.lockState token `locked` (NOT vendor LOCKED)', async () => {
    const user = setupUser()
    const device = canonicalLock([lockStateCap], {
      'lock.lockState': { kind: CapabilityKind.Enum, text: 'unlocked' },
    })
    render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: /^lock$/i }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-lock', {
        deviceType: CanonicalDeviceType.Lock,
        values: [{ key: 'lock.lockState', kind: CapabilityKind.Enum, tokenValue: 'locked' }],
      })
    })
  })

  it('interaction: clicking Unlock commits the canonical lock.lockState token `unlocked`', async () => {
    const user = setupUser()
    const device = canonicalLock([lockStateCap], {
      'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
    })
    render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: /^unlock$/i }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-lock', {
        deviceType: CanonicalDeviceType.Lock,
        values: [{ key: 'lock.lockState', kind: CapabilityKind.Enum, tokenValue: 'unlocked' }],
      })
    })
  })
})

const lockStateWithUnlatchCap: CapabilityAvailability = {
  key: 'lock.lockState',
  kind: CapabilityKind.Enum,
  controllable: true,
  label: 'Lock state',
  allowedTokens: ['locked', 'unlocked', 'locking', 'unlocking', 'unlatched', 'jammed', 'unknown'],
}

const doorStateCap: CapabilityAvailability = {
  key: 'lock.doorState',
  kind: CapabilityKind.Enum,
  controllable: false,
  label: 'Door state',
  allowedTokens: ['open', 'closed', 'opening', 'closing', 'ajar'],
}

const changedByCap: CapabilityAvailability = {
  key: 'lock.changedBy',
  kind: CapabilityKind.Text,
  controllable: false,
  label: 'Changed by',
}

describe('an uncatalogued lock state is humanized, never printed raw', () => {
  it('renders a token the switch does not name through the shared formatter', () => {
    renderControl({ lockState: 'unknown_error' })

    expect(formatCanonicalToken('unknown_error')).toBe('Unknown error')
    expect(screen.getByText('Unknown error')).toBeInTheDocument()
    expect(screen.queryByText('unknown_error')).not.toBeInTheDocument()
  })

  it('renders `unknown` the way the Basic tile renders it, not in lower case', () => {
    renderControl({ lockState: 'unknown' })

    expect(formatCanonicalToken('unknown')).toBe('Unknown')
    expect(screen.getByText('Unknown')).toBeInTheDocument()
    expect(screen.queryByText('unknown')).not.toBeInTheDocument()
  })

  it('keeps a readable fallback for an empty token rather than rendering nothing', () => {
    expect(formatCanonicalToken('')).toBe('')
    renderControl({ lockState: '' })

    expect(screen.getByText('Unknown')).toBeInTheDocument()
  })
})

describe('LockDeviceControl (HAP-E: lock property gaps)', () => {
  describe('transitional states (locking / unlocking)', () => {
    it('shows Locking label and spinner overlay when lockState is `locking`', () => {
      const device = canonicalLock([lockStateWithUnlatchCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locking' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.getByText('Locking…')).toBeInTheDocument()
      expect(document.querySelector('[role="progressbar"]')).toBeInTheDocument()
    })

    it('shows Unlocking label and spinner overlay when lockState is `unlocking`', () => {
      const device = canonicalLock([lockStateWithUnlatchCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'unlocking' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.getByText('Unlocking…')).toBeInTheDocument()
      expect(document.querySelector('[role="progressbar"]')).toBeInTheDocument()
    })

    it('disables Lock and Unlock buttons during transitional locking state', () => {
      const device = canonicalLock([lockStateWithUnlatchCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locking' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.getByRole('button', { name: /^lock$/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /^unlock$/i })).toBeDisabled()
    })

    it('disables Lock and Unlock buttons during transitional unlocking state', () => {
      const device = canonicalLock([lockStateWithUnlatchCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'unlocking' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.getByRole('button', { name: /^lock$/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /^unlock$/i })).toBeDisabled()
    })

    it('renders transitional status hint text when locking', () => {
      const device = canonicalLock([lockStateWithUnlatchCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locking' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.getByText(/lock mechanism is in motion/i)).toBeInTheDocument()
    })

    it('does NOT show a spinner when lockState is stable (locked)', () => {
      const device = canonicalLock([lockStateWithUnlatchCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(document.querySelector('[role="progressbar"]')).toBeNull()
    })
  })

  describe('Unlatch button (HAP-E)', () => {
    it('Unlatch button is NOT rendered when descriptor does not include "unlatched" in allowedTokens', () => {
      const device = canonicalLock([lockStateCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'unlocked' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.queryByTestId('unlatch-button')).toBeNull()
    })

    it('Unlatch button IS rendered when "unlatched" appears in lock.lockState allowedTokens', () => {
      const device = canonicalLock([lockStateWithUnlatchCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'unlocked' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.getByTestId('unlatch-button')).toBeInTheDocument()
    })

    it('clicking Unlatch commits canonical lock.lockState token `unlatched`', async () => {
      const user = setupUser()
      const device = canonicalLock([lockStateWithUnlatchCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })

      await user.click(screen.getByTestId('unlatch-button'))

      await waitFor(() => {
        expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-lock', {
          deviceType: CanonicalDeviceType.Lock,
          values: [{ key: 'lock.lockState', kind: CapabilityKind.Enum, tokenValue: 'unlatched' }],
        })
      })
    })

    it('Unlatch button is disabled when canControl is false', () => {
      const device = canonicalLock([lockStateWithUnlatchCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'unlocked' },
      })
      render(<LockDeviceControl device={device} canControl={false} />, { wrapper: createWrapper() })
      expect(screen.getByTestId('unlatch-button')).toBeDisabled()
    })

    it('Unlatch button is disabled during transitional state', () => {
      const device = canonicalLock([lockStateWithUnlatchCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locking' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.getByTestId('unlatch-button')).toBeDisabled()
    })
  })

  describe('door-state chip (HAP-E: lock.doorState)', () => {
    it('door-state chip is NOT in the DOM when descriptor omits lock.doorState', () => {
      const device = canonicalLock([lockStateCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.queryByTestId('door-state-chip')).toBeNull()
    })

    it('door-state chip IS in the DOM when descriptor declares lock.doorState and a value is present', () => {
      const device = canonicalLock([lockStateCap, doorStateCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
        'lock.doorState': { kind: CapabilityKind.Enum, text: 'closed' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.getByTestId('door-state-chip')).toBeInTheDocument()
    })

    it('door-state chip shows human-readable label for "closed"', () => {
      const device = canonicalLock([lockStateCap, doorStateCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
        'lock.doorState': { kind: CapabilityKind.Enum, text: 'closed' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.getByText('Door closed')).toBeInTheDocument()
    })

    it('door-state chip shows human-readable label for "open"', () => {
      const device = canonicalLock([lockStateCap, doorStateCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
        'lock.doorState': { kind: CapabilityKind.Enum, text: 'open' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.getByText('Door open')).toBeInTheDocument()
    })

    it('door-state chip shows human-readable label for "ajar"', () => {
      const device = canonicalLock([lockStateCap, doorStateCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
        'lock.doorState': { kind: CapabilityKind.Enum, text: 'ajar' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.getByText('Door ajar')).toBeInTheDocument()
    })

    it('door-state chip is NOT rendered when descriptor declares lock.doorState but state is null', () => {
      const device = canonicalLock([lockStateCap, doorStateCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
        'lock.doorState': null,
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.queryByTestId('door-state-chip')).toBeNull()
    })
  })

  describe('changed-by line (HAP-E: lock.changedBy)', () => {
    it('"Last changed by" line is NOT in the DOM when descriptor omits lock.changedBy', () => {
      const device = canonicalLock([lockStateCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.queryByTestId('changed-by')).toBeNull()
    })

    it('"Last changed by" line IS rendered when descriptor declares lock.changedBy and a value is present', () => {
      const device = canonicalLock([lockStateCap, changedByCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
        'lock.changedBy': { kind: CapabilityKind.Text, text: 'alice' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.getByTestId('changed-by')).toBeInTheDocument()
      expect(screen.getByText(/Last changed by: alice/i)).toBeInTheDocument()
    })

    it('"Last changed by" line shows value from action_source_name alias (any text value)', () => {
      const device = canonicalLock([lockStateCap, changedByCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
        'lock.changedBy': { kind: CapabilityKind.Text, text: 'keypad' },
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.getByText(/Last changed by: keypad/i)).toBeInTheDocument()
    })

    it('"Last changed by" line is NOT rendered when value is null (anti-fabrication)', () => {
      const device = canonicalLock([lockStateCap, changedByCap], {
        'lock.lockState': { kind: CapabilityKind.Enum, text: 'locked' },
        'lock.changedBy': null,
      })
      render(<LockDeviceControl device={device} canControl />, { wrapper: createWrapper() })
      expect(screen.queryByTestId('changed-by')).toBeNull()
    })
  })
})
