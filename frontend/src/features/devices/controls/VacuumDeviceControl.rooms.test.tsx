import { act, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { describe, it, expect, vi, beforeEach } from 'vitest'
import { VacuumDeviceControl } from './VacuumDeviceControl'
import { PENDING_TOKEN_SET_TTL_MS } from './useOptimisticTokenSet'
import type { TypedVacuumDevice } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  CanonicalDeviceType,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'
import { flushPending } from '../../../test/settle'

const Rooms = ['Kuchnia', 'Salon', 'Sypialnia', 'Przedpokój', 'Łazienka', 'Balkon']

const activityCap: CapabilityAvailability = {
  key: 'vacuum.activity',
  kind: CapabilityKind.Enum,
  controllable: false,
  label: 'Activity',
  allowedTokens: ['cleaning', 'docked', 'idle', 'paused', 'returning', 'error'],
}

const selectedAreasCap: CapabilityAvailability = {
  key: 'vacuum.selectedAreas',
  kind: CapabilityKind.TokenSet,
  controllable: true,
  label: 'Selected areas',
  allowedTokens: Rooms,
}

const currentAreaCap: CapabilityAvailability = {
  key: 'vacuum.currentArea',
  kind: CapabilityKind.OpenEnum,
  controllable: false,
  label: 'Current area',
  allowedTokens: Rooms,
}

describe('VacuumDeviceControl — rooms', () => {
  beforeEach(() => {
    vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
  })

  it('says "Whole home" once, as a pressed chip, when nothing is selected', async () => {
    const user = setupUser()
    render(<VacuumDeviceControl device={vacuum({ selected: [] })} canControl />, { wrapper: wrapper() })

    expect(screen.getAllByText('Whole home')).toHaveLength(1)
    expect(screen.getByTestId('vacuum-rooms-whole-home')).toHaveAttribute('aria-pressed', 'true')
    expect(screen.queryByTestId('vacuum-rooms-counter')).not.toBeInTheDocument()

    await user.click(screen.getByTestId('vacuum-rooms-whole-home'))
    expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).not.toHaveBeenCalled()
  })

  it('counts the selection as a fraction and names the room underway', () => {
    render(
      <VacuumDeviceControl device={vacuum({ selected: ['Kuchnia', 'Przedpokój'], current: 'Kuchnia' })} canControl />,
      { wrapper: wrapper() },
    )

    expect(screen.getByTestId('vacuum-rooms-counter')).toHaveTextContent('2 of 6 selected')
    expect(screen.getByTestId('vacuum-rooms-whole-home')).toHaveAttribute('aria-pressed', 'false')
    expect(screen.getByTestId('vacuum-current-area')).toHaveTextContent('Currently cleaning: Kuchnia')
  })

  it('names rooms the device only numbers, keeps each one\'s number while another is underway, and still sends the device token', async () => {
    const user = setupUser()
    const numbered = ['Area 11001', 'Kuchnia', 'Area 11002']
    const device = mkDevice(
      [
        activityCap,
        { ...selectedAreasCap, allowedTokens: numbered },
        { ...currentAreaCap, allowedTokens: numbered },
      ],
      {
        'vacuum.activity': { kind: CapabilityKind.Enum, text: 'cleaning' },
        'vacuum.selectedAreas': { kind: CapabilityKind.TokenSet, tokens: [] },
        'vacuum.currentArea': { kind: CapabilityKind.OpenEnum, text: 'Area 11009' },
      },
    )
    render(<VacuumDeviceControl device={device} canControl />, { wrapper: wrapper() })

    expect(screen.getByText('Unnamed area 1')).toBeInTheDocument()
    expect(screen.getByText('Unnamed area 2')).toBeInTheDocument()
    expect(screen.queryByText(/Area 1100\d/)).toBeNull()
    expect(screen.getByTestId('vacuum-current-area')).toHaveTextContent('Currently cleaning: Unnamed area 3')

    await user.click(screen.getByText('Unnamed area 2'))
    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-vacuum', {
        deviceType: CanonicalDeviceType.Vacuum,
        values: [{ key: 'vacuum.selectedAreas', kind: CapabilityKind.TokenSet, tokensValue: ['Area 11002'] }],
      })
    })
  })

  it('adds a room to the set rather than replacing it', async () => {
    const user = setupUser()
    render(<VacuumDeviceControl device={vacuum({ selected: ['Kuchnia'] })} canControl />, { wrapper: wrapper() })

    await user.click(screen.getByTestId('vacuum-room-chip-salon'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-vacuum', {
        deviceType: CanonicalDeviceType.Vacuum,
        values: [{
          key: 'vacuum.selectedAreas',
          kind: CapabilityKind.TokenSet,
          tokensValue: ['Kuchnia', 'Salon'],
        }],
      })
    })
  })

  it('deselects a room that was already chosen', async () => {
    const user = setupUser()
    render(
      <VacuumDeviceControl device={vacuum({ selected: ['Kuchnia', 'Salon'] })} canControl />,
      { wrapper: wrapper() },
    )

    await user.click(screen.getByTestId('vacuum-room-chip-kuchnia'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-vacuum', {
        deviceType: CanonicalDeviceType.Vacuum,
        values: [{ key: 'vacuum.selectedAreas', kind: CapabilityKind.TokenSet, tokensValue: ['Salon'] }],
      })
    })
  })

  it('pressing "Whole home" sends an empty set, which is how "the whole home" is said', async () => {
    const user = setupUser()
    render(<VacuumDeviceControl device={vacuum({ selected: ['Kuchnia'] })} canControl />, { wrapper: wrapper() })

    await user.click(screen.getByTestId('vacuum-rooms-whole-home'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-vacuum', {
        deviceType: CanonicalDeviceType.Vacuum,
        values: [{ key: 'vacuum.selectedAreas', kind: CapabilityKind.TokenSet, tokensValue: [] }],
      })
    })
  })

  it('keeps the first room when a second is clicked before the vacuum has reported back', async () => {
    const user = setupUser()
    render(<VacuumDeviceControl device={vacuum({ selected: [] })} canControl />, { wrapper: wrapper() })

    await user.click(screen.getByTestId('vacuum-room-chip-kuchnia'))
    await user.click(screen.getByTestId('vacuum-room-chip-salon'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenLastCalledWith('test-vacuum', {
        deviceType: CanonicalDeviceType.Vacuum,
        values: [{
          key: 'vacuum.selectedAreas',
          kind: CapabilityKind.TokenSet,
          tokensValue: ['Kuchnia', 'Salon'],
        }],
      })
    })
  })

  it('does not claim "Whole home" for a vacuum that has never reported its selection', () => {
    render(<VacuumDeviceControl device={vacuum({ selected: null })} canControl />, { wrapper: wrapper() })

    expect(screen.getByTestId('vacuum-rooms-counter')).toHaveTextContent('Not reported yet')
    expect(screen.getByTestId('vacuum-rooms-whole-home')).toHaveAttribute('aria-pressed', 'false')
    expect(screen.getByTestId('vacuum-rooms-whole-home')).toBeEnabled()
  })

  it('shows a selected room the device no longer offers, but never sends it back', async () => {
    const user = setupUser()
    render(
      <VacuumDeviceControl device={vacuum({ selected: ['Strych', 'Kuchnia'] })} canControl />,
      { wrapper: wrapper() },
    )

    expect(screen.getByTestId('vacuum-room-chip-strych')).toBeInTheDocument()
    expect(screen.getByTestId('vacuum-rooms-counter')).toHaveTextContent('2 of 7 selected')
    expect(screen.getByTestId('vacuum-rooms-stale')).toHaveTextContent('Strych')

    await user.click(screen.getByTestId('vacuum-room-chip-salon'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-vacuum', {
        deviceType: CanonicalDeviceType.Vacuum,
        values: [{
          key: 'vacuum.selectedAreas',
          kind: CapabilityKind.TokenSet,
          tokensValue: ['Kuchnia', 'Salon'],
        }],
      })
    })
  })

  it('lets a room the device no longer offers be deselected', async () => {
    const user = setupUser()
    render(
      <VacuumDeviceControl device={vacuum({ selected: ['Strych', 'Kuchnia'] })} canControl />,
      { wrapper: wrapper() },
    )

    await user.click(screen.getByTestId('vacuum-room-chip-strych'))

    await waitFor(() => {
      expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).toHaveBeenCalledWith('test-vacuum', {
        deviceType: CanonicalDeviceType.Vacuum,
        values: [{ key: 'vacuum.selectedAreas', kind: CapabilityKind.TokenSet, tokensValue: ['Kuchnia'] }],
      })
    })
  })

  it('refuses a change whose only remaining room is one the device no longer offers', async () => {
    const user = setupUser()
    render(
      <VacuumDeviceControl device={vacuum({ selected: ['Strych', 'Kuchnia'] })} canControl />,
      { wrapper: wrapper() },
    )

    await user.click(screen.getByTestId('vacuum-room-chip-kuchnia'))

    await flushPending()
    expect(vi.mocked(apiClient.devices.sendCanonicalCommand)).not.toHaveBeenCalled()
    expect(screen.getByTestId('vacuum-rooms-counter')).toHaveTextContent('2 of 7 selected')
  })

  it('keeps naming the stale room while the accepted change is still in flight', async () => {
    const user = setupUser()
    render(
      <VacuumDeviceControl device={vacuum({ selected: ['Strych', 'Kuchnia'] })} canControl />,
      { wrapper: wrapper() },
    )

    await user.click(screen.getByTestId('vacuum-room-chip-salon'))

    expect(screen.getByTestId('vacuum-rooms-stale')).toHaveTextContent('Strych')
    expect(screen.getByTestId('vacuum-room-chip-strych')).toBeInTheDocument()
  })

  it('renders the rooms a vacuum reports even when it advertises no list of them', () => {
    const device = mkDevice(
      [activityCap, { ...selectedAreasCap, allowedTokens: undefined }],
      {
        'vacuum.activity': { kind: CapabilityKind.Enum, text: 'docked' },
        'vacuum.selectedAreas': { kind: CapabilityKind.TokenSet, tokens: ['Kuchnia'] },
      },
    )

    render(<VacuumDeviceControl device={device} canControl />, { wrapper: wrapper() })

    expect(screen.getByTestId('vacuum-room-chip-kuchnia')).toBeInTheDocument()
    expect(screen.getByTestId('vacuum-rooms-counter')).toHaveTextContent('1 of 1 selected')
    expect(screen.queryByTestId('vacuum-rooms-stale')).not.toBeInTheDocument()
  })

  it('says nothing about stale rooms when every selected room is still offered', () => {
    render(<VacuumDeviceControl device={vacuum({ selected: ['Kuchnia'] })} canControl />, { wrapper: wrapper() })

    expect(screen.queryByTestId('vacuum-rooms-stale')).not.toBeInTheDocument()
  })

  it('gives up the optimistic overlay when the vacuum never applies the command', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      const user = setupUser()
      render(<VacuumDeviceControl device={vacuum({ selected: ['Kuchnia'] })} canControl />, { wrapper: wrapper() })

      await user.click(screen.getByTestId('vacuum-room-chip-salon'))
      expect(screen.getByTestId('vacuum-rooms-counter')).toHaveTextContent('2 of 6 selected')

      await act(async () => {
        await vi.advanceTimersByTimeAsync(PENDING_TOKEN_SET_TTL_MS - 1000)
      })
      expect(screen.getByTestId('vacuum-rooms-counter')).toHaveTextContent('2 of 6 selected')

      await act(async () => {
        await vi.advanceTimersByTimeAsync(2000)
      })

      expect(screen.getByTestId('vacuum-rooms-counter')).toHaveTextContent('1 of 6 selected')
    } finally {
      vi.useRealTimers()
    }
  })

  it('keeps the overlay short enough to be a stand-in rather than a second source of truth', () => {
    expect(PENDING_TOKEN_SET_TTL_MS).toBeGreaterThanOrEqual(5_000)
    expect(PENDING_TOKEN_SET_TTL_MS).toBeLessThanOrEqual(30_000)
  })

  it('does not turn "never reported" into a permanent claim', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true })
    try {
      const user = setupUser()
      render(<VacuumDeviceControl device={vacuum({ selected: null })} canControl />, { wrapper: wrapper() })

      await user.click(screen.getByTestId('vacuum-rooms-whole-home'))
      await act(async () => {
        await vi.advanceTimersByTimeAsync(PENDING_TOKEN_SET_TTL_MS + 1000)
      })

      expect(screen.getByTestId('vacuum-rooms-counter')).toHaveTextContent('Not reported yet')
    } finally {
      vi.useRealTimers()
    }
  })

  it('names the room underway for a vacuum that offers no selectable areas', () => {
    const device = mkDevice([activityCap, currentAreaCap], {
      'vacuum.activity': { kind: CapabilityKind.Enum, text: 'cleaning' },
      'vacuum.currentArea': { kind: CapabilityKind.OpenEnum, text: 'Kuchnia' },
    })

    render(<VacuumDeviceControl device={device} canControl />, { wrapper: wrapper() })

    expect(screen.queryByTestId('vacuum-rooms')).not.toBeInTheDocument()
    expect(screen.getByTestId('vacuum-current-area')).toHaveTextContent('Currently cleaning: Kuchnia')
  })

  it('shows no rooms block at all for a vacuum that never advertised service areas', () => {
    const device = mkDevice([activityCap], {
      'vacuum.activity': { kind: CapabilityKind.Enum, text: 'docked' },
    })

    render(<VacuumDeviceControl device={device} canControl />, { wrapper: wrapper() })

    expect(screen.queryByTestId('vacuum-rooms')).not.toBeInTheDocument()
  })

  it('disables every room control for a viewer who cannot control the device', () => {
    render(<VacuumDeviceControl device={vacuum({ selected: ['Kuchnia'] })} canControl={false} />, {
      wrapper: wrapper(),
    })

    expect(screen.getByTestId('vacuum-room-chip-salon')).toBeDisabled()
    expect(screen.getByTestId('vacuum-rooms-whole-home')).toBeDisabled()
  })
})

function vacuum({ selected, current }: { selected: string[] | null; current?: string }): TypedVacuumDevice {
  const capabilities = [activityCap, selectedAreasCap]
  const state: Record<string, CanonicalCapabilityStateValue | null> = {
    'vacuum.activity': { kind: CapabilityKind.Enum, text: current ? 'cleaning' : 'docked' },
    'vacuum.selectedAreas': { kind: CapabilityKind.TokenSet, tokens: selected ?? undefined },
  }

  if (current) {
    capabilities.push(currentAreaCap)
    state['vacuum.currentArea'] = { kind: CapabilityKind.OpenEnum, text: current }
  }

  return mkDevice(capabilities, state)
}

function mkDevice(
  capabilities: CapabilityAvailability[],
  canonicalState: Record<string, CanonicalCapabilityStateValue | null>,
): TypedVacuumDevice {
  return {
    id: 'test-vacuum',
    deviceType: 'Vacuum',
    sourceId: 'src-1',
    friendlyName: 'Dreame X50',
    availability: 'Online',
    roomId: null,
    roomName: null,
    capturedAtUtc: '2026-09-03T21:00:00Z',
    lastSeenAtUtc: '2026-09-03T21:00:00Z',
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
    availabilityDescriptor: { deviceType: 'Vacuum', capabilities },
    canonicalState,
  }
}

function wrapper() {
  const qc = new QueryClient({ defaultOptions: { mutations: { retry: false } } })
  return function Wrapper({ children }: { children: React.ReactNode }) {
    return <QueryClientProvider client={qc}>{children}</QueryClientProvider>
  }
}
