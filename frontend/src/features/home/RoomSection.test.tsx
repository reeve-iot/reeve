import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, screen, within } from '@testing-library/react'
import { render } from '../../test/render'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

import type { TypedDeviceSummary } from '../../contracts/typedDeviceContracts'
import { CapabilityKind } from '../../contracts/capabilityAvailability'
import { apiClient } from '../../lib/api'
import { RoomSection } from './RoomSection'

const MINUTES_AGO = new Date(Date.now() - 3 * 60 * 1000).toISOString()

function buildDevice(id: string, friendlyName: string): TypedDeviceSummary {
  return {
    id,
    deviceType: 'Light',
    sourceId: `src-${id}`,
    friendlyName,
    roomId: null,
    roomName: null,
    availability: 'Online',
    capturedAtUtc: MINUTES_AGO,
    lastSeenAtUtc: MINUTES_AGO,
    freshness: 'Fresh',
    isControllable: true,
    effectiveAccess: {
      deviceId: id,
      canView: true,
      canControl: true,
      resolutionSource: 'RolePermissions',
      overrideMode: null,
    },
    unmappedProperties: [],
    availabilityDescriptor: {
      deviceType: 'Light',
      capabilities: [
        { key: 'light.isOn', kind: CapabilityKind.Toggle, controllable: true, label: 'Power', isCritical: false },
      ],
    },
    canonicalState: { 'light.isOn': { kind: CapabilityKind.Toggle, toggle: true } },
  } as unknown as TypedDeviceSummary
}

const DEVICES = [
  buildDevice('11111111-1111-4111-8111-111111111111', 'Lampa sufitowa'),
  buildDevice('22222222-2222-4222-8222-222222222222', 'Lampka nocna'),
  buildDevice('33333333-3333-4333-8333-333333333333', 'Gniazdko przy biurku'),
]

function createClient() {
  return new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
}

function renderSection(devices: TypedDeviceSummary[], onOpenDevice = vi.fn()) {
  const result = render(
    <QueryClientProvider client={createClient()}>
      <RoomSection title="Salon" devices={devices} onOpenDevice={onOpenDevice} />
    </QueryClientProvider>,
  )
  return { ...result, onOpenDevice }
}

beforeEach(() => {
  vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
    favoriteDeviceIds: [],
    customProperties: {},
  })
  vi.spyOn(apiClient.devices, 'sendCanonicalCommand').mockResolvedValue(undefined as never)
})

afterEach(() => {
  cleanup()
})

describe('layout / role/name a11y', () => {
  it('renders the section heading and one tile per device', () => {
    renderSection(DEVICES)

    const section = screen.getByRole('region', { name: 'Salon' })
    expect(within(section).getByRole('heading', { name: 'Salon' })).toBeInTheDocument()

    const tiles = within(section).getAllByTestId('basic-device-tile')
    expect(tiles).toHaveLength(DEVICES.length)
    for (const device of DEVICES) {
      expect(within(section).getByText(device.friendlyName)).toBeInTheDocument()
    }
  })

  it('hands the tapped device back to the open handler', async () => {
    const user = setupUser()
    const { onOpenDevice } = renderSection(DEVICES)

    await user.click(screen.getByText('Lampka nocna'))

    expect(onOpenDevice).toHaveBeenCalledWith(DEVICES[1], expect.any(String))
  })

  it('reports the section by the heading id its own region is labelled by', async () => {
    const user = setupUser()
    const { onOpenDevice } = renderSection(DEVICES)

    const region = screen.getByRole('region', { name: 'Salon' })
    await user.click(screen.getByText('Lampka nocna'))

    const reported = (onOpenDevice as ReturnType<typeof vi.fn>).mock.calls[0][1] as string
    expect(reported).toBe(region.getAttribute('aria-labelledby'))
    expect(document.getElementById(reported)).toHaveTextContent('Salon')
  })

  it('uses the heading id the caller owns, so the caller can address the section', () => {
    render(
      <QueryClientProvider client={createClient()}>
        <RoomSection
          title="Salon"
          headingId="start-section-salon"
          devices={DEVICES}
          onOpenDevice={vi.fn()}
        />
      </QueryClientProvider>,
    )

    const region = screen.getByRole('region', { name: 'Salon' })
    expect(region).toHaveAttribute('aria-labelledby', 'start-section-salon')
    expect(document.getElementById('start-section-salon')).toHaveTextContent('Salon')
  })

  it('renders the heading with no tiles for an empty device list', () => {
    renderSection([])

    expect(screen.getByRole('heading', { name: 'Salon' })).toBeInTheDocument()
    expect(screen.queryAllByTestId('basic-device-tile')).toHaveLength(0)
  })
})

describe('mount budget', () => {
  function renderCapped(initialVisibleCount: number | undefined) {
    return render(
      <QueryClientProvider client={createClient()}>
        <RoomSection
          title="Salon"
          devices={DEVICES}
          onOpenDevice={vi.fn()}
          initialVisibleCount={initialVisibleCount}
        />
      </QueryClientProvider>,
    )
  }

  it('mounts only the first initialVisibleCount tiles and names the rest on the reveal control', () => {
    renderCapped(1)

    const section = screen.getByRole('region', { name: 'Salon' })
    expect(within(section).getAllByTestId('basic-device-tile')).toHaveLength(1)
    expect(within(section).getByText('Lampa sufitowa')).toBeInTheDocument()
    expect(within(section).queryByText('Lampka nocna')).not.toBeInTheDocument()
    expect(within(section).queryByText('Gniazdko przy biurku')).not.toBeInTheDocument()
    expect(within(section).getByRole('button', { name: 'Show all (3)' })).toBeInTheDocument()
  })

  it('keeps the room heading reachable when the budget defers the whole section', () => {
    renderCapped(0)

    const section = screen.getByRole('region', { name: 'Salon' })
    expect(within(section).getByRole('heading', { name: 'Salon' })).toBeInTheDocument()
    expect(within(section).queryAllByTestId('basic-device-tile')).toHaveLength(0)
    expect(within(section).getByRole('button', { name: 'Show all (3)' })).toBeInTheDocument()
  })

  it('mounts every remaining tile when the resident reveals the section', async () => {
    const user = setupUser()
    renderCapped(0)

    expect(screen.queryAllByTestId('basic-device-tile')).toHaveLength(0)

    await user.click(screen.getByRole('button', { name: 'Show all (3)' }))

    const section = screen.getByRole('region', { name: 'Salon' })
    expect(within(section).getAllByTestId('basic-device-tile')).toHaveLength(DEVICES.length)
    for (const device of DEVICES) {
      expect(within(section).getByText(device.friendlyName)).toBeInTheDocument()
    }
    expect(
      within(section).queryByRole('button', { name: /^Show all/ }),
    ).not.toBeInTheDocument()
  })

  it('mounts every tile and adds no control when no budget is given', () => {
    renderCapped(undefined)

    const section = screen.getByRole('region', { name: 'Salon' })
    expect(within(section).getAllByTestId('basic-device-tile')).toHaveLength(DEVICES.length)
    expect(
      within(section).queryByRole('button', { name: /^Show all/ }),
    ).not.toBeInTheDocument()
  })

  it('adds no control when the budget covers the whole section', () => {
    renderCapped(DEVICES.length)

    const section = screen.getByRole('region', { name: 'Salon' })
    expect(within(section).getAllByTestId('basic-device-tile')).toHaveLength(DEVICES.length)
    expect(
      within(section).queryByRole('button', { name: /^Show all/ }),
    ).not.toBeInTheDocument()
  })
})
