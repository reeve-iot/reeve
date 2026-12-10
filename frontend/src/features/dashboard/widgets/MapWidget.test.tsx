import React from 'react'
import { screen, waitFor } from '@testing-library/react'
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { ThemeProvider } from '@mui/material/styles'
import { theme } from '../../../lib/theme'
import { render as rtlRender } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { server } from '../../../test/server'
import { testIds, geofencesFixture, usersFixture } from '../../../test/fixtures'
import { MapWidget } from './MapWidget'
import { BasicMapPage } from '../../geofences/BasicMapPage'
import { escapeAttribution } from './escapeAttribution'
import { apiClient } from '../../../lib/api'
import type { MapWidget as MapWidgetType } from '../types'
import { useAuthStore } from '../../auth/authStore'
import type { CurrentUser } from '../../../contracts/generated/identity'

function renderWithProviders(ui: React.ReactElement) {
  const queryClient = new QueryClient({
    defaultOptions: { queries: { retry: false } },
  })
  return rtlRender(
    <ThemeProvider theme={theme}>
      <QueryClientProvider client={queryClient}>
        {ui}
      </QueryClientProvider>
    </ThemeProvider>,
  )
}

const baseWidget: MapWidgetType = {
  id: 'map-1',
  type: 'map',
  label: null,
  centerLat: 52.2297,
  centerLng: 21.0122,
  zoom: 13,
  showLocations: false,
  showGeofences: false,
  historyHours: 0,
  tileUrl: null,
  tileAttribution: null,
}

const alexUserId = testIds.alexUser

const locationHistoryFixture = [
  {
    userId: alexUserId,
    latitude: 52.2297,
    longitude: 21.0122,
    altitude: null,
    accuracy: null,
    speed: null,
    heading: null,
    recordedAtUtc: new Date(Date.now() - 2 * 3600 * 1000).toISOString(),
    deviceKind: 'Phone',
    reporterLabel: null,
  },
  {
    userId: alexUserId,
    latitude: 52.2310,
    longitude: 21.0140,
    altitude: null,
    accuracy: null,
    speed: null,
    heading: null,
    recordedAtUtc: new Date(Date.now() - 1 * 3600 * 1000).toISOString(),
    deviceKind: 'Phone',
    reporterLabel: null,
  },
]

describe('MapWidget', () => {
  beforeEach(() => {
    const mockUser: CurrentUser = {
      id: testIds.alexUser,
      userName: 'alex',
      displayName: 'Alex',
      email: 'alex@example.com',
      mustChangePassword: false,
      roles: ['admin'],
      permissions: ['home.manage', 'devices.view'],
    }
    useAuthStore.setState({
      status: 'authenticated',
      user: mockUser,
    })

    server.use(
      http.get(`/api/locations/user/:userId/history`, ({ params }) => {
        return HttpResponse.json(
          locationHistoryFixture.map((fix) => ({ ...fix, userId: params.userId as string })),
        )
      }),
      http.get(`/api/locations/user/:userId/latest`, ({ params }) => {
        const loc = locationHistoryFixture.find(l => l.userId === params.userId)
        if (!loc) return new HttpResponse(null, { status: 404 })
        return HttpResponse.json(loc)
      }),
      http.get('/api/locations/users/latest', () =>
        HttpResponse.json(usersFixture.map((user) => ({ ...locationHistoryFixture[1], userId: user.id }))),
      ),
    )
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
  })

  it('auth store has home.manage permission', () => {
    const state = useAuthStore.getState()
    expect(state.user?.permissions).toContain('home.manage')
  })

  it('renders map container', () => {
    renderWithProviders(<MapWidget widget={baseWidget} />)
    expect(screen.getByTestId('map-container')).toBeInTheDocument()
  })

  it('renders Circle elements for each geofence when showGeofences is true', async () => {
    renderWithProviders(
      <MapWidget widget={{ ...baseWidget, showGeofences: true }} />
    )

    await waitFor(() => {
      const circles = screen.getAllByTestId('map-circle')
      expect(circles).toHaveLength(geofencesFixture.length)
    })

    const circles = screen.getAllByTestId('map-circle')
    const homeCircle = circles.find(
      c => Number(c.getAttribute('data-lat')) === geofencesFixture[0].latitude
    )
    expect(homeCircle).toBeDefined()
    expect(Number(homeCircle!.getAttribute('data-radius'))).toBe(geofencesFixture[0].radiusMeters)
  })

  it('does not render Circle elements when showGeofences is false', () => {
    renderWithProviders(<MapWidget widget={{ ...baseWidget, showGeofences: false }} />)
    expect(screen.queryByTestId('map-circle')).not.toBeInTheDocument()
  })

  it('renders Polyline elements for each user with history when historyHours > 0', async () => {
    renderWithProviders(
      <MapWidget widget={{ ...baseWidget, historyHours: 24 }} />
    )

    await waitFor(() => {
      expect(screen.getAllByTestId('map-polyline').length).toBeGreaterThan(0)
    })

    const polylines = screen.getAllByTestId('map-polyline')
    const polyline = polylines[0]
    expect(Number(polyline.getAttribute('data-length'))).toBe(locationHistoryFixture.length)
  })

  it('does not render Polyline when historyHours is 0', () => {
    renderWithProviders(<MapWidget widget={{ ...baseWidget, historyHours: 0 }} />)
    expect(screen.queryByTestId('map-polyline')).not.toBeInTheDocument()
  })

  it('renders both Circle and Polyline when both options are enabled', async () => {
    renderWithProviders(
      <MapWidget widget={{ ...baseWidget, showGeofences: true, historyHours: 24 }} />
    )

    await waitFor(() => {
      expect(screen.getAllByTestId('map-circle').length).toBeGreaterThan(0)
      expect(screen.getAllByTestId('map-polyline').length).toBeGreaterThan(0)
    })
  })

  it('stamps the geofence and history layers with their identity classes', async () => {
    renderWithProviders(
      <MapWidget widget={{ ...baseWidget, showGeofences: true, historyHours: 24 }} />
    )

    await waitFor(() => {
      expect(screen.getAllByTestId('map-circle').length).toBeGreaterThan(0)
      expect(screen.getAllByTestId('map-polyline').length).toBeGreaterThan(0)
    })

    for (const circle of screen.getAllByTestId('map-circle')) {
      expect(circle).toHaveClass('map-widget-geofence')
    }
    for (const polyline of screen.getAllByTestId('map-polyline')) {
      expect(polyline).toHaveClass('map-widget-history')
    }
  })

  it('renders Marker elements for users with latest location when showLocations is true (admin)', async () => {
    server.use(
      http.get('/api/admin/users', () => HttpResponse.json(usersFixture)),
      http.get(`/api/locations/users/latest`, () =>
        HttpResponse.json([locationHistoryFixture[1]]),
      ),
    )

    renderWithProviders(
      <MapWidget widget={{ ...baseWidget, showLocations: true }} />
    )

    await waitFor(() => {
      expect(screen.getAllByTestId('map-marker').length).toBeGreaterThan(0)
    })

    expect(screen.getAllByTestId('map-marker')).toHaveLength(1)
  })

  it('renders both handsets of one user, named', async () => {
    const bothHandsets = [
      {
        userId: alexUserId, latitude: 54.1, longitude: 18.6, altitude: null, accuracy: 10,
        speed: null, heading: null, recordedAtUtc: new Date().toISOString(),
        deviceKind: 'Phone', reporterLabel: 'install-a',
        logicalDeviceId: '11111111-1111-4111-8111-111111111111', deviceLabel: 'Alex — Pixel 8',
      },
      {
        userId: alexUserId, latitude: 54.2, longitude: 18.7, altitude: null, accuracy: 10,
        speed: null, heading: null, recordedAtUtc: new Date().toISOString(),
        deviceKind: 'Phone', reporterLabel: 'install-b',
        logicalDeviceId: '22222222-2222-4222-8222-222222222222', deviceLabel: 'Alex — Pixel 10',
      },
    ]
    server.use(http.get('/api/locations/users/latest', () => HttpResponse.json(bothHandsets)))

    renderWithProviders(<MapWidget widget={{ ...baseWidget, showLocations: true }} />)

    await waitFor(() => {
      expect(screen.getAllByTestId('map-marker')).toHaveLength(2)
    })
    expect(screen.getByText('Alex — Pixel 8')).toBeInTheDocument()
    expect(screen.getByText('Alex — Pixel 10')).toBeInTheDocument()
  })
})

describe('MapWidget (member with locations.view, without home.manage)', () => {
  beforeEach(() => {
    useAuthStore.setState({
      status: 'authenticated',
      user: {
        id: testIds.alexUser,
        userName: 'petra',
        displayName: 'Petra',
        email: 'petra@example.com',
        mustChangePassword: false,
        roles: ['family-member'],
        permissions: ['devices.view', 'locations.view', 'geofences.view'],
      },
    })
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
  })

  it('draws the other members from the household feed, without asking for the admin roster', async () => {
    const roster = vi.fn()
    server.use(
      http.get('/api/admin/users', () => {
        roster()
        return new HttpResponse(null, { status: 403 })
      }),
      http.get('/api/locations/users/latest', () =>
        HttpResponse.json([{
          ...locationHistoryFixture[1],
          userId: '99999999-9999-4999-8999-999999999999',
          reporterLabel: 'install-x',
          logicalDeviceId: '33333333-3333-4333-8333-333333333333',
          deviceLabel: 'Olga — Pixel 9',
        }]),
      ),
    )

    renderWithProviders(<MapWidget widget={{ ...baseWidget, showLocations: true }} />)

    expect(await screen.findByText('Olga — Pixel 9')).toBeInTheDocument()
    expect(roster).not.toHaveBeenCalled()
  })

  it('draws the trail of a member who has reported, fetched by that member', async () => {
    const memberId = '99999999-9999-4999-8999-999999999999'
    const asked: string[] = []
    server.use(
      http.get('/api/locations/users/latest', () =>
        HttpResponse.json([{ ...locationHistoryFixture[1], userId: memberId }]),
      ),
      http.get('/api/locations/user/:userId/history', ({ params }) => {
        asked.push(params.userId as string)
        return HttpResponse.json(locationHistoryFixture.map((fix) => ({ ...fix, userId: memberId })))
      }),
    )

    renderWithProviders(<MapWidget widget={{ ...baseWidget, historyHours: 24 }} />)

    await waitFor(() => expect(screen.getAllByTestId('map-polyline').length).toBeGreaterThan(0))
    expect(asked).toEqual([memberId])
  })
})

describe('MapWidget (non-admin user without home.manage)', () => {
  beforeEach(() => {
    const mockUserNoHomeManage: CurrentUser = {
      id: testIds.alexUser,
      userName: 'alex',
      displayName: 'Alex',
      email: 'alex@example.com',
      mustChangePassword: false,
      roles: ['household-member'],
      permissions: ['devices.view'],
    }
    useAuthStore.setState({
      status: 'authenticated',
      user: mockUserNoHomeManage,
    })

    server.use(
      http.get('/api/locations/me/history', () => {
        return HttpResponse.json(locationHistoryFixture)
      }),
      http.get('/api/locations/me/devices/latest', () => {
        return HttpResponse.json([locationHistoryFixture[1]])
      }),
    )
  })

  afterEach(() => {
    useAuthStore.setState({ status: 'unknown', user: null })
  })

  it('user without home.manage does not have permission', () => {
    const state = useAuthStore.getState()
    expect(state.user?.permissions).not.toContain('home.manage')
  })

  it('renders Polyline for current user using me/history endpoint when historyHours > 0', async () => {
    renderWithProviders(
      <MapWidget widget={{ ...baseWidget, historyHours: 24 }} />
    )

    await waitFor(() => {
      expect(screen.getAllByTestId('map-polyline').length).toBeGreaterThan(0)
    })

    const polylines = screen.getAllByTestId('map-polyline')
    expect(polylines[0].getAttribute('data-length')).toBe(String(locationHistoryFixture.length))
  })

  it('renders own latest location marker when showLocations is true for non-admin', async () => {
    renderWithProviders(
      <MapWidget widget={{ ...baseWidget, showLocations: true }} />
    )

    await waitFor(() => {
      expect(screen.getAllByTestId('map-marker')).toHaveLength(1)
    })
  })

  it('does not render location markers when no latest location is available', async () => {
    server.use(
      http.get('/api/locations/me/devices/latest', () => HttpResponse.json([])),
    )

    const spy = vi.spyOn(apiClient.locations, 'getMyDevicesLatest')

    renderWithProviders(
      <MapWidget widget={{ ...baseWidget, showLocations: true }} />
    )

    await waitFor(() => expect(spy).toHaveBeenCalled())
    expect(screen.queryByTestId('map-marker')).not.toBeInTheDocument()
  })

  it('survives sharing one QueryClient with the map page', async () => {
    const shared = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    const render = (ui: React.ReactElement) =>
      rtlRender(
        <ThemeProvider theme={theme}>
          <QueryClientProvider client={shared}>{ui}</QueryClientProvider>
        </ThemeProvider>,
      )

    const page = render(<BasicMapPage />)
    await waitFor(() => expect(screen.getByTestId('map-container')).toBeInTheDocument())
    page.unmount()

    const act = () => render(<MapWidget widget={{ ...baseWidget, showLocations: true }} />)
    expect(act).not.toThrow()
    await waitFor(() => expect(screen.getByTestId('map-container')).toBeInTheDocument())
  })

  it('renders Circle elements for geofences for non-admin when showGeofences is true', async () => {
    renderWithProviders(
      <MapWidget widget={{ ...baseWidget, showGeofences: true }} />
    )

    await waitFor(() => {
      expect(screen.getAllByTestId('map-circle')).toHaveLength(geofencesFixture.length)
    })
  })
})

describe('escapeAttribution (stored-XSS guard)', () => {
  it('escapes an HTML-injection payload so no live markup survives', () => {
    const out = escapeAttribution('<img src=x onerror="alert(1)">')
    expect(out).not.toContain('<img')
    expect(out).not.toContain('onerror="')
    expect(out).toContain('&lt;img')
  })

  it('escapes all of & < > " \'', () => {
    expect(escapeAttribution(`&<>"'`)).toBe('&amp;&lt;&gt;&quot;&#39;')
  })

  it('leaves plain attribution text intact (no markup)', () => {
    expect(escapeAttribution('Map data 2026 ACME')).toBe('Map data 2026 ACME')
  })
})
