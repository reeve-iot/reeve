import { render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { ChimeDeviceControl } from './ChimeDeviceControl'
import type { TypedChimeDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'

const baseDevice: TypedChimeDevice = {
  id: 'test-chime',
  deviceType: 'Chime',
  sourceId: 'src-chime-1',
  friendlyName: 'Hall chime',
  availability: 'Online',
  roomId: null,
  roomName: null,
  capturedAtUtc: '2026-12-12T10:00:00Z',
  lastSeenAtUtc: '2026-12-12T10:00:00Z',
  freshness: 'Fresh',
  isControllable: true,
  effectiveAccess: {
    deviceId: 'test-chime',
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

const commandCap: CapabilityAvailability = {
  key: 'chime.command',
  kind: CapabilityKind.Enum,
  controllable: true,
  label: 'Command',
  allowedTokens: ['play'],
}

const soundCap: CapabilityAvailability = {
  key: 'chime.sound',
  kind: CapabilityKind.OpenEnum,
  controllable: true,
  label: 'Sound',
  allowedTokens: ['ding', 'dong', 'westminster'],
}

const enabledCap: CapabilityAvailability = {
  key: 'chime.enabled',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'Enabled',
}

function canonicalChime(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedChimeDevice {
  return { ...baseDevice, availabilityDescriptor: { deviceType: 'Chime', capabilities }, canonicalState }
}

const fullChime = (enabled = true) =>
  canonicalChime([commandCap, soundCap, enabledCap], {
    'chime.sound': { kind: CapabilityKind.OpenEnum, text: 'ding' },
    'chime.enabled': { kind: CapabilityKind.Toggle, toggle: enabled },
  })

beforeEach(() => {
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

describe('ChimeDeviceControl', () => {
  it('Play sends the play token on chime.command', async () => {
    const user = setupUser()
    render(<ChimeDeviceControl device={fullChime()} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('button', { name: 'Play' }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-chime', {
        deviceType: CanonicalDeviceType.Chime,
        values: [{ key: 'chime.command', kind: CapabilityKind.Enum, tokenValue: 'play' }],
      })
    })
  })

  it('Play is disabled without control rights', () => {
    render(<ChimeDeviceControl device={fullChime()} canControl={false} />, { wrapper: createWrapper() })

    expect(screen.getByRole('button', { name: 'Play' })).toBeDisabled()
  })

  it('shows no Play button when the device declares no command', () => {
    const device = canonicalChime([soundCap, enabledCap], {})
    render(<ChimeDeviceControl device={device} canControl />, { wrapper: createWrapper() })

    expect(screen.queryByRole('button', { name: 'Play' })).toBeNull()
  })

  it('turning the enabled switch off sends chime.enabled false', async () => {
    const user = setupUser()
    render(<ChimeDeviceControl device={fullChime(true)} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('switch'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-chime', {
        deviceType: CanonicalDeviceType.Chime,
        values: [{ key: 'chime.enabled', kind: CapabilityKind.Toggle, boolValue: false }],
      })
    })
  })

  it('picking a sound sends chime.sound as an open enum value', async () => {
    const user = setupUser()
    render(<ChimeDeviceControl device={fullChime()} canControl />, { wrapper: createWrapper() })

    await user.click(screen.getByRole('combobox'))
    await user.click(screen.getByRole('option', { name: /dong/i }))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-chime', {
        deviceType: CanonicalDeviceType.Chime,
        values: [{ key: 'chime.sound', kind: CapabilityKind.OpenEnum, textValue: 'dong' }],
      })
    })
  })

  it('compact view reports a disabled chime', () => {
    render(<ChimeDeviceControl device={fullChime(false)} canControl compact />, { wrapper: createWrapper() })

    expect(screen.getByText('Disabled')).toBeInTheDocument()
  })
})
