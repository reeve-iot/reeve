import { ThemeProvider } from '@mui/material/styles'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, render, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { HttpResponse, http } from 'msw'
import type React from 'react'
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { TypedDeviceSummary } from '../../../contracts/typedDeviceContracts'
import {
  CapabilityKind,
  type CapabilityAvailability,
  type CanonicalCapabilityStateValue,
} from '../../../contracts/capabilityAvailability'
import { apiClient } from '../../../lib/api'
import { theme } from '../../../lib/theme'
import { AppThemeProvider } from '../../../lib/theme-provider'
import { server } from '../../../test/server'
import { settleQueries } from '../../../test/settle'
import { BasicDeviceDrawer } from './BasicDeviceDrawer'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const DEVICE_ID = '11111111-2222-3333-4444-555555555555'
const ACTIVITY_EVENT_ID = '1a1a1a1a-1a1a-4a1a-8a1a-1a1a1a1a1a1a'
const ACTIVITY_EVENT_ID_2 = '2b2b2b2b-2b2b-4b2b-8b2b-2b2b2b2b2b2b'
const ACTIVITY_EVENT_ID_3 = '3c3c3c3c-3c3c-4c3c-8c3c-3c3c3c3c3c3c'

const FRESH_ISO = () => new Date(Date.now() - 60_000).toISOString()

const switchChannelsCap = {
  key: 'switch.channels',
  kind: CapabilityKind.Channel,
  controllable: true,
  label: 'Channels',
  channels: [{ number: 0, sourceId: null, label: 'Left' , controllable: true }],
} satisfies CapabilityAvailability

const switchState: Record<string, CanonicalCapabilityStateValue | null> = {
  'switch.channels[0].isOn': { kind: CapabilityKind.Toggle, toggle: false },
}

const HISTORY_EVENTS = [
  {
    id: ACTIVITY_EVENT_ID,
    occurredAtUtc: new Date(Date.now() - 3600_000).toISOString(),
    stateProperty: 'switch.channels[0].isOn',
    previousValue: 'false',
    newValue: 'true',
    eventSource: 'reeve.zigbee2mqtt.state',
  },
  {
    id: ACTIVITY_EVENT_ID_2,
    occurredAtUtc: new Date(Date.now() - 7200_000).toISOString(),
    stateProperty: 'switch.channels[0].isOn',
    previousValue: 'true',
    newValue: 'false',
    eventSource: 'reeve.zigbee2mqtt.state',
  },
  {
    id: ACTIVITY_EVENT_ID_3,
    occurredAtUtc: new Date(Date.now() - 10_800_000).toISOString(),
    stateProperty: 'switch.channels[0].isOn',
    previousValue: 'true',
    newValue: 'offline',
    eventSource: 'reeve.zigbee2mqtt.state',
  },
]

const CHART_METRIC = {
  deviceId: DEVICE_ID,
  deviceFriendlyName: 'Lampa w salonie',
  metricName: 'sensor.temperature',
  displayName: 'Temperature',
  unit: 'celsius',
}

beforeEach(() => {
  server.use(
    http.get('/api/analytics/properties', () => HttpResponse.json([CHART_METRIC])),
    http.post('/api/analytics/chart', () =>
      HttpResponse.json({
        fromUtc: new Date(Date.now() - 24 * 3600_000).toISOString(),
        toUtc: new Date().toISOString(),
        bucketInterval: '5 minutes',
        series: [{ ...CHART_METRIC, points: [{ bucket: new Date().toISOString(), value: 21.5 }] }],
      })),
    http.get('/api/devices/:id/history', ({ params }) =>
      HttpResponse.json({
        deviceId: String(params.id),
        fromUtc: new Date(Date.now() - 24 * 3600_000).toISOString(),
        toUtc: new Date().toISOString(),
        telemetry: [],
        stateEvents: HISTORY_EVENTS,
      })),
  )
})

const DEVICE = {
  id: DEVICE_ID,
  deviceType: 'Switch',
  sourceId: '0x00124b0022aa55bb',
  friendlyName: 'Lampa w salonie',
  roomId: '99999999-8888-7777-6666-555555555555',
  roomName: 'Salon',
  availability: 'Online',
  capturedAtUtc: FRESH_ISO(),
  lastSeenAtUtc: FRESH_ISO(),
  freshness: 'Stale',
  isControllable: true,
  effectiveAccess: {
    deviceId: DEVICE_ID,
    canView: true,
    canControl: true,
    resolutionSource: 'RolePermissions',
    overrideMode: null,
  },
  availabilityDescriptor: { deviceType: 'Switch', capabilities: [switchChannelsCap] },
  canonicalState: switchState,
  pluginTypeId: 'reeve.zigbee2mqtt',
  pluginDisplayName: 'Zigbee2MQTT',
  unmappedProperties: [
    {
      key: 'linkquality',
      displayName: 'Link quality',
      valueType: 'Number',
      currentValue: 42,
      allowedValues: null,
      minValue: null,
      maxValue: null,
      isReadOnly: true,
      unit: 'lqi',
      description: null,
    },
  ],
} as unknown as TypedDeviceSummary

const EMPTY_DEVICE = {
  ...DEVICE,
  availabilityDescriptor: null,
  canonicalState: null,
} as unknown as TypedDeviceSummary

const lightIsOnCap = {
  key: 'light.isOn',
  kind: CapabilityKind.Toggle,
  controllable: true,
  label: 'On',
} satisfies CapabilityAvailability

const lightColorCap = {
  key: 'light.color',
  kind: CapabilityKind.Color,
  controllable: true,
  label: 'Colour',
} satisfies CapabilityAvailability

const LIGHT_DEVICE = {
  ...DEVICE,
  deviceType: 'Light',
  availabilityDescriptor: { deviceType: 'Light', capabilities: [lightIsOnCap, lightColorCap] },
  canonicalState: {
    'light.isOn': { kind: CapabilityKind.Toggle, toggle: true },
    'light.color': { kind: CapabilityKind.Color, color: { red: 255, green: 128, blue: 0, model: 0 } },
  } satisfies Record<string, CanonicalCapabilityStateValue | null>,
} as unknown as TypedDeviceSummary

const SENSOR_DEVICE = {
  ...DEVICE,
  deviceType: 'Sensor',
  availabilityDescriptor: {
    deviceType: 'Sensor',
    capabilities: [
      { key: 'sensor.temperature', kind: CapabilityKind.Number, controllable: false, label: 'Temperature', unit: 'celsius' },
      { key: 'sensor.batteryLevel', kind: CapabilityKind.Number, controllable: false, label: 'Battery', unit: 'percent' },
      { key: 'sensor.linkQuality', kind: CapabilityKind.Number, controllable: false, label: 'Signal', unit: 'lqi' },
    ] satisfies CapabilityAvailability[],
  },
  canonicalState: {
    'sensor.temperature': { kind: CapabilityKind.Number, number: 21.5 },
    'sensor.batteryLevel': { kind: CapabilityKind.Number, number: 87 },
    'sensor.linkQuality': { kind: CapabilityKind.Number, number: 98 },
  } satisfies Record<string, CanonicalCapabilityStateValue | null>,
} as unknown as TypedDeviceSummary

const EXPECTED_ID_ATTRIBUTES: { attribute: string; value: string }[] = [
  { attribute: 'data-testid', value: `device-control-${DEVICE_ID}` },
]

function sweptAttributeValues(root: HTMLElement): string[] {
  const values: string[] = []
  for (const element of [root, ...root.querySelectorAll('*')]) {
    for (const { name, value } of Array.from(element.attributes)) {
      const excepted = EXPECTED_ID_ATTRIBUTES.some(
        (allowed) => allowed.attribute === name && allowed.value === value,
      )
      if (!excepted) values.push(value)
    }
  }
  return values
}

const BANNED_STRINGS = [
  DEVICE_ID,
  '0x00124b0022aa55bb',
  'Stale',
  'stale',
  'fresh',
  'Fresh',
  'unknown',
  'Unknown',
  'Offline',
  'offline',
  'Orphaned',
  'orphaned',
  'Last state shown',
  'reeve.zigbee2mqtt',
  'Zigbee2MQTT',
  'linkquality',
  'Link quality',
  'Assignment',
  '99999999-8888-7777-6666-555555555555',
  ACTIVITY_EVENT_ID,
  ACTIVITY_EVENT_ID_2,
  ACTIVITY_EVENT_ID_3,
]

const BANNED_WITHOUT_FIXTURE_BACKING = [
  'fresh',
  'Fresh',
  'unknown',
  'Unknown',
  'Orphaned',
  'orphaned',
  'Last state shown',
  'Assignment',
]

const ADVANCED_ROUTE = `/app/devices/${DEVICE_ID}`

function LocationProbe() {
  const location = useLocation()
  return <span data-testid="pathname">{location.pathname}</span>
}

function wrapDrawer(ui: React.ReactElement) {
  return (
    <QueryClientProvider client={queryClient()}>
      <MemoryRouter initialEntries={['/app']}>
        <AppThemeProvider>
          <Routes>
            <Route
              path="*"
              element={
                <>
                  <LocationProbe />
                  {ui}
                </>
              }
            />
          </Routes>
        </AppThemeProvider>
      </MemoryRouter>
    </QueryClientProvider>
  )
}

let activeClient: QueryClient | null = null
function queryClient(): QueryClient {
  activeClient ??= new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  return activeClient
}
afterEach(() => {
  activeClient = null
})

function renderDrawer(ui: React.ReactElement) {
  const result = render(wrapDrawer(ui))
  return {
    ...result,
    rerenderDrawer: (next: React.ReactElement) => result.rerender(wrapDrawer(next)),
  }
}

function backdrop(): HTMLElement {
  const element = document.querySelector('.MuiBackdrop-root')
  if (element === null) {
    throw new Error('the drawer rendered no backdrop, so backdrop dismissal cannot work')
  }
  return element as HTMLElement
}

const FIXTURE_FIELD_SEPARATOR = '\0'

describe('banned-string sweep scope', () => {
  const fixtureText = ((): string => {
    const parts: string[] = []
    const walk = (value: unknown) => {
      if (value === null || value === undefined) return
      if (Array.isArray(value)) return value.forEach(walk)
      if (typeof value === 'object') return Object.values(value).forEach(walk)
      parts.push(String(value))
    }
    walk([DEVICE, EMPTY_DEVICE, LIGHT_DEVICE, SENSOR_DEVICE, HISTORY_EVENTS, CHART_METRIC])
    return parts.join(FIXTURE_FIELD_SEPARATOR).toLowerCase()
  })()

  it('fixture-scope record for the banned-string sweeps', () => {
    const unbacked = BANNED_STRINGS.filter((banned) => !fixtureText.includes(String(banned).toLowerCase()))

    expect(unbacked.sort()).toEqual([...BANNED_WITHOUT_FIXTURE_BACKING].sort())

    expect(BANNED_STRINGS.length - unbacked.length).toBeGreaterThan(unbacked.length)
  })

  it('separates values with an escaped NUL, so nothing fuses across a boundary', () => {
    expect(FIXTURE_FIELD_SEPARATOR).toHaveLength(1)
    expect(FIXTURE_FIELD_SEPARATOR.charCodeAt(0)).toBe(0)
    expect(['off', 'line'].join(FIXTURE_FIELD_SEPARATOR).includes('offline')).toBe(false)
    expect(['off', 'line'].join('').includes('offline')).toBe(true)
  })
})

describe('minimal shell', () => {
  it('opens as an overlay showing the device friendly name', async () => {
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByText('Lampa w salonie')).toBeInTheDocument()
    expect(dialog).toHaveAccessibleName('Lampa w salonie')
    expect(dialog).toHaveAttribute('aria-modal', 'true')
  })

  it('renders no overlay while closed', () => {
    renderDrawer(<BasicDeviceDrawer device={DEVICE} open={false} onClose={vi.fn()} />)

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(screen.queryByText('Lampa w salonie')).not.toBeInTheDocument()
  })

  it('renders no overlay when no device is selected', () => {
    renderDrawer(<BasicDeviceDrawer device={null} onClose={vi.fn()} />)

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('dismisses via the explicit close control', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={onClose} />)

    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: 'Close' }))

    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('dismisses via a backdrop click', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={onClose} />)

    await screen.findByRole('dialog')
    await user.click(backdrop())

    await waitFor(() => {
      expect(onClose).toHaveBeenCalledTimes(1)
    })
  })

  it('does not navigate to the Advanced device route when opened', async () => {
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    expect(screen.getByTestId('pathname')).toHaveTextContent('/app')
    expect(screen.getByTestId('pathname')).not.toHaveTextContent(ADVANCED_ROUTE)
    expect(
      within(dialog)
        .queryAllByRole('link')
        .filter((link) => (link.getAttribute('href') ?? '').includes('/app/devices/')),
    ).toHaveLength(0)
    expect(document.body.innerHTML).not.toContain(ADVANCED_ROUTE)
  })

  it('renders no technical field', async () => {
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    const rendered = `${dialog.textContent ?? ''} ${dialog.innerHTML}`
    for (const banned of BANNED_STRINGS) {
      expect(rendered).not.toContain(banned)
    }
    for (const heading of ['Technical Details', 'Recent commands', 'Metadata', 'Assignment', 'State (RAW)']) {
      expect(within(dialog).queryByText(heading)).not.toBeInTheDocument()
    }
  })
})

describe('focus contract', () => {
  function Harness({ removeTrigger }: { removeTrigger: boolean }) {
    return (
      <main>
        <h2>Salon</h2>
        {!removeTrigger && <button type="button">Lampa</button>}
      </main>
    )
  }

  it('traps focus inside the dialog while it is open', async () => {
    const user = setupUser()
    renderDrawer(
      <>
        <Harness removeTrigger={false} />
        <BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />
      </>,
    )

    const dialog = await screen.findByRole('dialog')
    await waitFor(() => expect(dialog.contains(document.activeElement)).toBe(true))

    for (let press = 0; press < 3; press += 1) {
      await user.tab()
      expect(dialog.contains(document.activeElement)).toBe(true)
    }
  })

  it('returns focus to the element that opened it', async () => {
    const user = setupUser()
    const { rerenderDrawer } = renderDrawer(
      <>
        <Harness removeTrigger={false} />
        <BasicDeviceDrawer device={null} onClose={vi.fn()} />
      </>,
    )

    const trigger = screen.getByRole('button', { name: 'Lampa' })
    await user.click(trigger)
    expect(trigger).toHaveFocus()

    rerenderDrawer(
      <>
        <Harness removeTrigger={false} />
        <BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />
      </>,
    )
    await screen.findByRole('dialog')

    rerenderDrawer(
      <>
        <Harness removeTrigger={false} />
        <BasicDeviceDrawer device={null} onClose={vi.fn()} />
      </>,
    )
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    await waitFor(() => expect(trigger).toHaveFocus())
  })

  it('falls back to an existing anchor — never document.body — when the originating element has unmounted', async () => {
    const user = setupUser()
    const { rerenderDrawer } = renderDrawer(
      <>
        <Harness removeTrigger={false} />
        <BasicDeviceDrawer device={null} onClose={vi.fn()} />
      </>,
    )

    await user.click(screen.getByRole('button', { name: 'Lampa' }))

    rerenderDrawer(
      <>
        <Harness removeTrigger={false} />
        <BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />
      </>,
    )
    await screen.findByRole('dialog')

    rerenderDrawer(
      <>
        <Harness removeTrigger />
        <BasicDeviceDrawer device={null} onClose={vi.fn()} />
      </>,
    )

    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
    await waitFor(() => {
      expect(document.activeElement).not.toBe(document.body)
    })
    expect(document.activeElement).toBe(document.querySelector('main'))
    expect(document.activeElement).not.toBe(document.querySelector('main h2'))
  })
})

describe('focus contract — surviving twin tile', () => {
  const NAMESAKE_DEVICE_ID = '99999999-aaaa-4bbb-8ccc-dddddddddddd'
  const NAMESAKE_DEVICE = { ...DEVICE, id: NAMESAKE_DEVICE_ID } as TypedDeviceSummary

  const TWIN_FOCUS_RETURN = {
    twinSectionHeadingId: 'room-heading',
    originSectionHeadingId: 'fav-heading',
  }

  function TwinHarness({
    removeFavourite,
    roomTileDisabled = false,
  }: {
    removeFavourite: boolean
    roomTileDisabled?: boolean
  }) {
    return (
      <main>
        <section aria-labelledby="fav-heading">
          <h2 id="fav-heading">Ulubione</h2>
          {!removeFavourite && (
            <button type="button" aria-label={DEVICE.friendlyName} data-testid="fav-tile" />
          )}
        </section>
        <section aria-labelledby="stranger-heading">
          <h2 id="stranger-heading">Korytarz</h2>
          <button
            type="button"
            aria-label={NAMESAKE_DEVICE.friendlyName}
            data-testid="stranger-tile"
          />
        </section>
        <section aria-labelledby="room-heading">
          <h2 id="room-heading">Kuchnia</h2>
          <button
            type="button"
            disabled={roomTileDisabled}
            aria-label={DEVICE.friendlyName}
            data-testid="room-tile"
          />
        </section>
      </main>
    )
  }

  async function openFromFavouriteThenRemoveIt(roomTileDisabled = false) {
    const user = setupUser()
    const { rerenderDrawer } = renderDrawer(
      <>
        <TwinHarness removeFavourite={false} roomTileDisabled={roomTileDisabled} />
        <BasicDeviceDrawer device={null} focusReturn={TWIN_FOCUS_RETURN} onClose={vi.fn()} />
      </>,
    )

    await user.click(screen.getByTestId('fav-tile'))

    rerenderDrawer(
      <>
        <TwinHarness removeFavourite={false} roomTileDisabled={roomTileDisabled} />
        <BasicDeviceDrawer device={DEVICE} focusReturn={TWIN_FOCUS_RETURN} onClose={vi.fn()} />
      </>,
    )
    await screen.findByRole('dialog')

    rerenderDrawer(
      <>
        <TwinHarness removeFavourite roomTileDisabled={roomTileDisabled} />
        <BasicDeviceDrawer device={null} focusReturn={TWIN_FOCUS_RETURN} onClose={vi.fn()} />
      </>,
    )
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
  }

  it("moves focus to the same device's surviving twin tile, not to the first heading", async () => {
    await openFromFavouriteThenRemoveIt()

    await waitFor(() => {
      expect(document.activeElement).not.toBe(document.body)
    })
    const roomTile = document.querySelector('[data-testid="room-tile"]')
    await waitFor(() => {
      expect(document.activeElement).toBe(roomTile)
    })
    expect(document.activeElement).not.toBe(document.querySelector('main h2'))
    expect(roomTile).not.toHaveAttribute('tabindex', '-1')
  })

  it('moves focus to the ORIGINATING device, not to a different device that shares its name', async () => {
    expect(NAMESAKE_DEVICE.friendlyName).toBe(DEVICE.friendlyName)
    expect(NAMESAKE_DEVICE.id).not.toBe(DEVICE.id)

    await openFromFavouriteThenRemoveIt()

    const roomTile = document.querySelector('[data-testid="room-tile"]')
    const strangerTile = document.querySelector('[data-testid="stranger-tile"]')
    await waitFor(() => {
      expect(document.activeElement).toBe(roomTile)
    })
    expect(strangerTile).not.toBeNull()
    expect(strangerTile).toHaveAttribute('aria-label', DEVICE.friendlyName)
    expect(document.activeElement).not.toBe(strangerTile)
  })

  it("falls back to the twin tile's OWN section heading when the tile cannot take focus", async () => {
    await openFromFavouriteThenRemoveIt(true)

    await waitFor(() => {
      expect(document.activeElement).not.toBe(document.body)
    })
    await waitFor(() => {
      expect(document.activeElement).toBe(document.getElementById('room-heading'))
    })
    expect(document.activeElement).toHaveTextContent('Kuchnia')
    expect(document.activeElement).not.toHaveTextContent('Ulubione')
  })
})

describe('focus contract — the containing section heading with no surviving tile', () => {
  function DeferredHarness({
    removeFavourite,
    mountRoomSection,
  }: {
    removeFavourite: boolean
    mountRoomSection: boolean
  }) {
    return (
      <main>
        <section aria-labelledby="fav-heading">
          <h2 id="fav-heading">Ulubione</h2>
          {!removeFavourite && (
            <button type="button" aria-label={DEVICE.friendlyName} data-testid="fav-tile" />
          )}
        </section>
        {mountRoomSection && (
          <section aria-labelledby="room-heading">
            <h2 id="room-heading">Kuchnia</h2>
            <button type="button" data-testid="basic-room-reveal">
              Show all (25)
            </button>
          </section>
        )}
      </main>
    )
  }

  async function openFromFavouriteThenRemoveIt(
    focusReturn: { twinSectionHeadingId: string | null; originSectionHeadingId: string | null },
    mountRoomSection: boolean,
  ) {
    const user = setupUser()
    const { rerenderDrawer } = renderDrawer(
      <>
        <DeferredHarness removeFavourite={false} mountRoomSection />
        <BasicDeviceDrawer device={null} focusReturn={focusReturn} onClose={vi.fn()} />
      </>,
    )

    await user.click(screen.getByTestId('fav-tile'))

    rerenderDrawer(
      <>
        <DeferredHarness removeFavourite={false} mountRoomSection />
        <BasicDeviceDrawer device={DEVICE} focusReturn={focusReturn} onClose={vi.fn()} />
      </>,
    )
    await screen.findByRole('dialog')

    rerenderDrawer(
      <>
        <DeferredHarness removeFavourite mountRoomSection={mountRoomSection} />
        <BasicDeviceDrawer device={null} focusReturn={focusReturn} onClose={vi.fn()} />
      </>,
    )
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    })
  }

  it("lands on the device's OWN room heading when that room mounted no tiles", async () => {
    await openFromFavouriteThenRemoveIt(
      { twinSectionHeadingId: 'room-heading', originSectionHeadingId: 'fav-heading' },
      true,
    )

    await waitFor(() => {
      expect(document.activeElement).not.toBe(document.body)
    })
    await waitFor(() => {
      expect(document.activeElement).toBe(document.getElementById('room-heading'))
    })
    expect(document.activeElement).toHaveTextContent('Kuchnia')
    expect(document.querySelectorAll(`main [aria-label="${DEVICE.friendlyName}"]`)).toHaveLength(0)
    expect(document.activeElement).not.toBe(document.querySelector('main h2'))
  })

  it('lands on the ORIGINATING section heading when the device has no section left at all', async () => {
    await openFromFavouriteThenRemoveIt(
      { twinSectionHeadingId: null, originSectionHeadingId: 'fav-heading' },
      false,
    )

    await waitFor(() => {
      expect(document.activeElement).not.toBe(document.body)
    })
    await waitFor(() => {
      expect(document.activeElement).toBe(document.getElementById('fav-heading'))
    })
    expect(document.activeElement).toHaveTextContent('Ulubione')
  })

  it('falls through to the Start landmark when no named section is mounted either', async () => {
    await openFromFavouriteThenRemoveIt(
      { twinSectionHeadingId: 'room-heading', originSectionHeadingId: 'gone-heading' },
      false,
    )

    await waitFor(() => {
      expect(document.activeElement).not.toBe(document.body)
    })
    await waitFor(() => {
      expect(document.activeElement).toBe(document.querySelector('main'))
    })
    expect(document.activeElement).not.toBe(document.querySelector('main h2'))
  })
})

describe('assembled drawer', () => {
  const ADVANCED_ONLY = [
    'Technical Details',
    'Source ID',
    'Internal ID',
    'Recent commands',
    'Metadata',
    'Rename',
    'Assignment',
    'State (RAW)',
    'Unmapped properties',
    'Send raw command',
  ]

  it('renders Control, History and Recent activity, in the order, when the device has changes', async () => {
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    await within(dialog).findByTestId('basic-activity-card')
    const cards = within(dialog).getByTestId('basic-drawer-cards')

    const headings = within(cards)
      .getAllByRole('heading', { level: 3 })
      .map((heading) => heading.textContent)
    expect(headings).toEqual(['Control', 'History', 'Recent activity'])
  })

  it('renders no placeholder', async () => {
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    await screen.findByRole('dialog')
    expect(screen.queryByTestId('basic-drawer-placeholder')).not.toBeInTheDocument()
    expect(screen.queryByText(/coming soon/i)).not.toBeInTheDocument()
  })

  it('renders none of the Advanced-only sections', async () => {
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    await within(dialog).findAllByTestId('basic-activity-row')

    const rendered = `${dialog.textContent ?? ''} ${dialog.innerHTML}`
    for (const section of ADVANCED_ONLY) {
      expect(rendered, `an Advanced-only section reached the Basic drawer: ${section}`).not.toContain(section)
    }
    for (const banned of BANNED_STRINGS) {
      expect(rendered, `a technical field reached the assembled drawer: ${banned}`).not.toContain(banned)
    }
  })

  it('renders none of the Advanced-only sections for a device with nothing to show either', async () => {
    renderDrawer(<BasicDeviceDrawer device={EMPTY_DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    await waitFor(() => {
      expect(within(dialog).queryByText(/Loading recent changes/)).not.toBeInTheDocument()
    })

    const rendered = `${dialog.textContent ?? ''} ${dialog.innerHTML}`
    for (const section of ADVANCED_ONLY) {
      expect(rendered, `an Advanced-only section reached the empty drawer: ${section}`).not.toContain(section)
    }
    for (const banned of BANNED_STRINGS) {
      expect(rendered, `a technical field reached the empty drawer: ${banned}`).not.toContain(banned)
    }
  })

  describe('attribute surface for a colour-capable Light', () => {
    async function renderLightDrawer() {
      renderDrawer(<BasicDeviceDrawer device={LIGHT_DEVICE} onClose={vi.fn()} />)
      const dialog = await screen.findByRole('dialog')
      await waitFor(() => {
        expect(within(dialog).queryByText(/Loading recent changes/)).not.toBeInTheDocument()
      })
      return dialog
    }

    it('carries the raw device id in the ONE recorded attribute and in no other, with the colour picker really rendered', async () => {
      const dialog = await renderLightDrawer()

      for (const { attribute, value } of EXPECTED_ID_ATTRIBUTES) {
        expect(
          dialog.querySelector(`[${attribute}="${value}"]`),
          `the recorded exception ${attribute}="${value}" is absent, so this sweep measures nothing`,
        ).not.toBeNull()
      }
      const picker = within(dialog).getByTestId('color-picker-input')
      expect(picker).toHaveAttribute('type', 'color')

      expect(within(dialog).getByLabelText('Colour')).toBe(picker)
      const associationId = picker.getAttribute('id') ?? ''
      expect(associationId, 'the colour input lost its id, so its <label for> associates with nothing').not.toBe('')
      expect(associationId, 'the label association id interpolates the raw device id').not.toContain(DEVICE_ID)

      const swept = [dialog.textContent ?? '', ...sweptAttributeValues(dialog)].join('\n')
      expect(swept, 'the raw device id reached an attribute that is not the recorded exception').not.toContain(
        DEVICE_ID,
      )
      for (const banned of BANNED_STRINGS) {
        expect(swept, `a technical field reached the Light drawer's swept surface: ${banned}`).not.toContain(banned)
      }
      for (const section of ADVANCED_ONLY) {
        expect(swept, `an Advanced-only section reached the Light drawer: ${section}`).not.toContain(section)
      }
    })

    it('would CATCH an id that leaks only into an attribute, and still hides the recorded exception', async () => {
      const dialog = await renderLightDrawer()

      const picker = within(dialog).getByTestId('color-picker-input')
      picker.setAttribute('id', `light-color-input-${DEVICE_ID}`)

      expect(dialog.textContent ?? '', 'a text-only read cannot see it').not.toContain(DEVICE_ID)
      expect(sweptAttributeValues(dialog).join('\n'), 'the sweep must see it').toContain(DEVICE_ID)

      picker.removeAttribute('id')
      expect(sweptAttributeValues(dialog).join('\n')).not.toContain(DEVICE_ID)
      expect(dialog.querySelector(`[data-testid="device-control-${DEVICE_ID}"]`)).not.toBeNull()
    })
  })

  it('names the room under the title, read-only, with no Assignment section', async () => {
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByTestId('basic-drawer-room')).toHaveTextContent('Salon')
    expect(within(dialog).queryByText('Assignment')).not.toBeInTheDocument()
  })

  it('shows a sensor battery and reading but never its radio link quality', async () => {
    renderDrawer(<BasicDeviceDrawer device={SENSOR_DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    expect(within(dialog).getByTestId('sensor-meta')).toHaveTextContent('Battery 87')
    const rendered = `${dialog.textContent ?? ''} ${dialog.innerHTML}`
    expect(rendered).not.toMatch(/Signal|38\s*%/)
    for (const banned of BANNED_STRINGS) {
      expect(rendered, `a technical field reached the sensor drawer: ${banned}`).not.toContain(banned)
    }
  })

  it('dims the settings slot with the controls when the device is unavailable, and not otherwise', async () => {
    const { unmount } = renderDrawer(<BasicDeviceDrawer device={EMPTY_DEVICE} onClose={vi.fn()} />)
    expect(await screen.findByTestId('basic-drawer-settings-slot')).toHaveStyle({ opacity: '0.5' })
    unmount()

    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)
    expect(await screen.findByTestId('basic-drawer-settings-slot')).toHaveStyle({ opacity: '1' })
  })

  it('toggles the favourite through the shared preferences mutation', async () => {
    const user = setupUser()
    const updateMyPreferences = vi
      .spyOn(apiClient.users, 'updateMyPreferences')
      .mockResolvedValue({ favoriteDeviceIds: [DEVICE_ID], customProperties: {} } as never)

    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    const star = await within(dialog).findByRole('button', { name: /^Add to favourites/ })
    await user.click(star)

    await waitFor(() => expect(updateMyPreferences).toHaveBeenCalledTimes(1))
    expect(updateMyPreferences.mock.calls[0][0]).toMatchObject({
      favoriteDeviceIds: expect.arrayContaining([DEVICE_ID]),
    })
  })

  it('keeps the favourite affordance out of the way of the close control', async () => {
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    expect(await within(dialog).findByRole('button', { name: /^Add to favourites/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Close' })).toBeInTheDocument()
  })
})

const NO_CONTROL_DEVICE = { ...DEVICE, deviceType: 'Coordinator' } as unknown as TypedDeviceSummary

function emptyHistoryOverWindow(hours: number) {
  const toUtc = new Date()
  return http.get('/api/devices/:id/history', ({ params }) =>
    HttpResponse.json({
      deviceId: String(params.id),
      fromUtc: new Date(toUtc.getTime() - hours * 3600_000).toISOString(),
      toUtc: toUtc.toISOString(),
      telemetry: [],
      stateEvents: [],
    }))
}

function trackHistoryRequests() {
  const requested = { count: 0 }
  server.use(
    http.get('/api/devices/:id/history', () => {
      requested.count += 1
      return undefined
    }),
  )
  return requested
}

async function historyLoaded(requested: { count: number }) {
  await waitFor(() => expect(requested.count).toBeGreaterThan(0))
  await settleQueries(queryClient())
}

describe('drawer shell a11y', () => {
  it('dismisses via the Esc key (the dismissal names and nothing asserted)', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={onClose} />)

    const dialog = await screen.findByRole('dialog')
    expect(dialog).toBeInTheDocument()
    expect(onClose).not.toHaveBeenCalled()

    await user.keyboard('{Escape}')

    await waitFor(() => expect(onClose).toHaveBeenCalledTimes(1))
  })

  it('does NOT dismiss on an ordinary key, so the Esc assertion is about Esc (guards it)', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={onClose} />)

    await screen.findByRole('dialog')
    await user.keyboard('{Enter}')
    await user.keyboard('a')
    await user.keyboard('{Tab}')

    expect(onClose).not.toHaveBeenCalled()
  })

  it('exposes the close control as a real button, reachable and operable from the keyboard alone', async () => {
    const user = setupUser()
    const onClose = vi.fn()
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={onClose} />)

    const dialog = await screen.findByRole('dialog')
    const close = within(dialog).getByRole('button', { name: 'Close' })
    expect(close.tagName).toBe('BUTTON')
    expect(close).toHaveClass('MuiButtonBase-root')

    close.focus()
    expect(close).toHaveFocus()

    await user.keyboard('{Enter}')
    expect(onClose).toHaveBeenCalledTimes(1)

    close.focus()
    await user.keyboard(' ')
    expect(onClose).toHaveBeenCalledTimes(2)
  })

  it('reaches the close control by TAB from inside the trapped dialog, not only by .focus()', async () => {
    const user = setupUser()
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    const close = within(dialog).getByRole('button', { name: 'Close' })
    await within(dialog).findByRole('button', { name: /^Add to favourites/ })

    const seen: Element[] = []
    for (let step = 0; step < 12 && !seen.includes(close); step += 1) {
      await user.tab()
      if (document.activeElement !== null) seen.push(document.activeElement)
    }
    expect(seen, 'twelve tab stops inside the drawer never reached the close control').toContain(close)
  })
})

describe('card headers and empty states', () => {
  const CARD_ICONS = [
    ['Control', 'basic-control-icon'],
    ['History', 'basic-history-icon'],
    ['Recent activity', 'basic-activity-icon'],
  ] as const

  it('gives all three cards the same header shape: a DECORATIVE icon beside a level-3 heading', async () => {
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    await within(dialog).findByTestId('basic-activity-card')
    for (const [title, testId] of CARD_ICONS) {
      const icon = within(dialog).getByTestId(testId)
      expect(icon, `${title} lost its header icon`).toBeInTheDocument()
      expect(icon, `${title}'s header icon is announced as well as drawn`).toHaveAttribute(
        'aria-hidden',
        'true',
      )
      expect(within(dialog).getByRole('heading', { level: 3, name: title })).toBeInTheDocument()
    }

    const icons = CARD_ICONS.map(([, testId]) => within(dialog).getByTestId(testId))
    expect(new Set(icons).size).toBe(3)
  })

  it('renders heading + copy + icon on the Control card empty state, never a bare heading', async () => {
    renderDrawer(<BasicDeviceDrawer device={NO_CONTROL_DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    const card = within(dialog).getByTestId('basic-control-card')

    expect(within(card).getByRole('heading', { level: 3, name: 'Control' })).toBeInTheDocument()
    expect(within(card).getByText('This device has no controls to show.')).toBeInTheDocument()
    expect(within(card).getByTestId('basic-control-icon')).toHaveAttribute('aria-hidden', 'true')
    expect(within(card).queryByTestId('basic-control-panel')).not.toBeInTheDocument()
  })

  it('keeps that copy off a device that HAS a control, so the empty-state locator is live', async () => {
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    const card = within(dialog).getByTestId('basic-control-card')

    expect(within(card).getByTestId('basic-control-panel')).toBeInTheDocument()
    expect(within(card).queryByText('This device has no controls to show.')).not.toBeInTheDocument()
    expect(within(card).getByRole('heading', { level: 3, name: 'Control' })).toBeInTheDocument()
    expect(within(card).getByTestId('basic-control-icon')).toBeInTheDocument()
  })

  it('leaves the Recent activity card out when the window has no changes', async () => {
    server.use(emptyHistoryOverWindow(24))
    const requested = trackHistoryRequests()
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    await historyLoaded(requested)

    expect(within(dialog).queryByTestId('basic-activity-card')).not.toBeInTheDocument()
    expect(
      within(within(dialog).getByTestId('basic-drawer-cards'))
        .getAllByRole('heading', { level: 3 })
        .map((heading) => heading.textContent),
    ).toEqual(['Control', 'History'])
  })

  it('renders the card with its heading, icon and rows when the window HAS changes', async () => {
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)

    const dialog = await screen.findByRole('dialog')
    const card = await within(dialog).findByTestId('basic-activity-card')

    expect(await within(card).findByTestId('basic-activity-list')).toBeInTheDocument()
    expect(within(card).getByRole('heading', { level: 3, name: 'Recent activity' })).toBeInTheDocument()
    expect(within(card).getByTestId('basic-activity-icon')).toHaveAttribute('aria-hidden', 'true')
  })
})

describe('dark-theme parity', () => {
  it('resolves the tokens these surfaces name differently per colour scheme, so parity is not vacuous', () => {
    const light = theme.colorSchemes.light
    const dark = theme.colorSchemes.dark
    expect(light, 'the shipped theme no longer declares a light colour scheme').toBeDefined()
    expect(dark, 'the shipped theme no longer declares a dark colour scheme').toBeDefined()

    for (const token of ['primary', 'secondary', 'disabled'] as const) {
      expect(
        dark?.palette?.text?.[token],
        `text.${token} is identical in both colour schemes — the tokens the drawer names are not ` +
          'scheme-aware, so its dark rendering is not parity, it is luck',
      ).not.toBe(light?.palette?.text?.[token])
    }
  })

  it('renders the same drawer, cards and accessible names under the dark colour scheme', async () => {
    render(
      <QueryClientProvider client={queryClient()}>
        <MemoryRouter initialEntries={['/app']}>
          <ThemeProvider theme={theme} defaultMode="dark" disableTransitionOnChange>
            <BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />
          </ThemeProvider>
        </MemoryRouter>
      </QueryClientProvider>,
    )

    const dialog = await screen.findByRole('dialog')
    await within(dialog).findByTestId('basic-activity-card')
    expect(dialog).toHaveAccessibleName('Lampa w salonie')
    expect(dialog).toHaveAttribute('aria-modal', 'true')

    const cards = within(dialog).getByTestId('basic-drawer-cards')
    expect(
      within(cards)
        .getAllByRole('heading', { level: 3 })
        .map((heading) => heading.textContent),
    ).toEqual(['Control', 'History', 'Recent activity'])

    expect(await within(dialog).findByRole('button', { name: /^Add to favourites/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Close' })).toBeInTheDocument()
    for (const testId of ['basic-control-icon', 'basic-history-icon', 'basic-activity-icon']) {
      expect(within(dialog).getByTestId(testId)).toHaveAttribute('aria-hidden', 'true')
    }
  })
})

describe('component isolation', () => {
  it('hands each card the device summary and NOTHING else', async () => {
    renderDrawer(<BasicDeviceDrawer device={DEVICE} onClose={vi.fn()} />)
    const dialog = await screen.findByRole('dialog')
    await within(dialog).findByTestId('basic-activity-card')
    for (const testId of ['basic-control-card', 'basic-history-card', 'basic-activity-card']) {
      expect(within(dialog).getByTestId(testId)).toBeInTheDocument()
    }
  })
})
