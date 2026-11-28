import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { render, screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { PresenceDeviceMap } from './PresenceDeviceMap'
import { server } from '../../../test/server'

const SUBJECT = {
  userId: '80e29995-64c4-4fe1-b954-784b262c663a',
  deviceKind: 'Phone',
  reporterLabel: null,
}

const USER_LATEST = `/api/locations/user/${SUBJECT.userId}/latest`
const ME_LATEST = '/api/locations/me/latest'

function fixture(overrides: Record<string, unknown> = {}) {
  return {
    userId: SUBJECT.userId,
    latitude: 55.1111111,
    longitude: 18.111111,
    altitude: null,
    accuracy: 100,
    speed: null,
    heading: null,
    recordedAtUtc: '2026-08-03T08:21:54Z',
    deviceKind: 0,
    reporterLabel: null,
    ...overrides,
  }
}

function stubFix(body: unknown, { path = USER_LATEST }: { path?: string } = {}) {
  server.use(
    http.get(path, () => HttpResponse.json(body)),
    http.get('/api/locations/user/:userId/history', () => HttpResponse.json([])),
    http.get('/api/locations/me/history', () => HttpResponse.json([])),
  )
}

function stubFailure(status: number, path = USER_LATEST) {
  server.use(
    http.get(path, () => HttpResponse.json({ title: 'nope', status }, { status })),
    http.get('/api/locations/user/:userId/history', () => HttpResponse.json([])),
    http.get('/api/locations/me/history', () => HttpResponse.json([])),
  )
}

function renderMap(props: Partial<React.ComponentProps<typeof PresenceDeviceMap>> = {}) {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
  return render(
    <QueryClientProvider client={client}>
      <PresenceDeviceMap
        locationSubject={SUBJECT}
        canSeeOtherUsers
        isOwnDevice={false}
        {...props}
      />
    </QueryClientProvider>,
  )
}

describe('PresenceDeviceMap', () => {
  it('drops a marker at the reported coordinates with an accuracy circle', async () => {
    stubFix(fixture())

    renderMap()

    const marker = await screen.findByTestId('map-marker')
    expect(marker).toHaveAttribute('data-lat', '55.1111111')
    expect(marker).toHaveAttribute('data-lng', '18.111111')
    expect(screen.getByTestId('map-circle')).toHaveAttribute('data-radius', '100')
  })

  it('shows the accuracy and the report time', async () => {
    stubFix(fixture())

    renderMap()

    expect(await screen.findByText(/±100 m/)).toBeInTheDocument()
    expect(screen.getByText(/Last reported/)).toBeInTheDocument()
  })

  it('omits the accuracy circle when the reporter sent no accuracy', async () => {
    stubFix(fixture({ accuracy: null }))

    renderMap()

    await screen.findByTestId('map-marker')
    expect(screen.queryByTestId('map-circle')).not.toBeInTheDocument()
    expect(screen.queryByText(/±/)).not.toBeInTheDocument()
  })

  it('says the phone has not shared a location when the API 404s', async () => {
    stubFailure(404)

    renderMap()

    expect(await screen.findByText(/has not shared a location yet/i)).toBeInTheDocument()
    expect(screen.queryByTestId('map-container')).not.toBeInTheDocument()
  })

  it('says permission is missing when the API 403s, without showing an error banner', async () => {
    stubFailure(403)

    renderMap()

    expect(await screen.findByText(/do not have permission/i)).toBeInTheDocument()
    expect(screen.queryByTestId('map-container')).not.toBeInTheDocument()
  })

  it('distinguishes a genuine failure from the two empty states', async () => {
    stubFailure(503)

    renderMap()

    await screen.findByRole('alert')
    expect(screen.queryByText(/has not shared a location yet/i)).not.toBeInTheDocument()
    expect(screen.queryByText(/do not have permission/i)).not.toBeInTheDocument()
    expect(screen.queryByTestId('map-container')).not.toBeInTheDocument()
  })

  it('never prints a freshness token, however old the last report is', async () => {
    stubFix(fixture({ recordedAtUtc: '2026-08-03T06:00:00Z' }))

    renderMap()

    expect(await screen.findByTestId('map-container')).toBeInTheDocument()
    expect(screen.getByText(/Last reported/)).toBeInTheDocument()
    for (const token of ['stale', 'fresh', 'unknown']) {
      expect(screen.queryByText(token)).not.toBeInTheDocument()
    }
  })

  it('states the age as a report time rather than a label', async () => {
    stubFix(fixture())

    renderMap()

    expect(await screen.findByText(/±100 m/)).toBeInTheDocument()
    expect(screen.getByText(/Last reported/)).toBeInTheDocument()
    expect(screen.queryByText('stale')).not.toBeInTheDocument()
  })

  it('reads its own device through the me endpoint, which needs no home.manage', async () => {
    stubFix(fixture({ accuracy: 50 }), { path: ME_LATEST })

    renderMap({ isOwnDevice: true, canSeeOtherUsers: false })

    expect(await screen.findByTestId('map-marker')).toBeInTheDocument()
    expect(screen.getByText(/±50 m/)).toBeInTheDocument()
  })

  it('falls back to the me endpoint for a member without home.manage', async () => {
    stubFix(fixture(), { path: ME_LATEST })

    renderMap({ isOwnDevice: false, canSeeOtherUsers: false })

    expect(await screen.findByTestId('map-marker')).toBeInTheDocument()
  })

  it('draws a trail once there are at least two history points', async () => {
    server.use(
      http.get(USER_LATEST, () => HttpResponse.json(fixture())),
      http.get('/api/locations/user/:userId/history', () =>
        HttpResponse.json([
          fixture({ recordedAtUtc: '2026-08-03T08:21:54Z' }),
          fixture({ latitude: 54.4, recordedAtUtc: '2026-08-03T07:00:00Z' }),
        ]),
      ),
    )

    renderMap()

    const trail = await screen.findByTestId('map-polyline')
    expect(trail).toHaveAttribute('data-length', '2')
  })

  it('draws no trail for a single history point', async () => {
    server.use(
      http.get(USER_LATEST, () => HttpResponse.json(fixture())),
      http.get('/api/locations/user/:userId/history', () => HttpResponse.json([fixture()])),
    )

    renderMap()

    await screen.findByTestId('map-marker')
    expect(screen.queryByTestId('map-polyline')).not.toBeInTheDocument()
  })
})
