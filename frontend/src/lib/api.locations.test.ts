import { describe, it, expect, beforeAll, afterAll, beforeEach } from 'vitest'
import { http, HttpResponse } from 'msw'
import { setupServer } from 'msw/node'
import { apiClient } from './api'
import { UNLABELLED_REPORTER } from '../contracts/locationContracts'

let capturedUrl: string | null = null

const fix = {
  userId: '00000000-0000-4000-8000-0000000000aa',
  latitude: 54.1,
  longitude: 18.6,
  altitude: null,
  accuracy: null,
  speed: null,
  heading: null,
  recordedAtUtc: '2026-06-01T00:00:00Z',
  deviceKind: 'Phone',
  reporterLabel: null,
}

const server = setupServer(
  http.get('/api/locations/me/latest', ({ request }) => {
    capturedUrl = request.url
    return HttpResponse.json(fix)
  }),
  http.get('/api/locations/me/history', ({ request }) => {
    capturedUrl = request.url
    return HttpResponse.json([fix])
  }),
)

beforeAll(() => server.listen({ onUnhandledFrame: 'error' }))
afterAll(() => server.close())
beforeEach(() => {
  capturedUrl = null
})

describe('reporter scoping wire contract', () => {
  it('sends the reserved value for the unlabelled reporter, never an empty one', async () => {
    await apiClient.locations.getMeLatestForReporter({ deviceKind: 'Phone', reporterLabel: null })

    const url = new URL(capturedUrl!)
    expect(url.searchParams.get('reporterLabel')).toBe(UNLABELLED_REPORTER)
    expect(url.searchParams.get('reporterLabel')).not.toBe('')
  })

  it('sends a real installation label unchanged', async () => {
    await apiClient.locations.getMeLatestForReporter({ deviceKind: 'Phone', reporterLabel: 'install-a' })

    expect(new URL(capturedUrl!).searchParams.get('reporterLabel')).toBe('install-a')
  })

  it('omits the parameter entirely when no reporter is given', async () => {
    await apiClient.locations.getMeLatestForReporter()

    expect(new URL(capturedUrl!).searchParams.has('reporterLabel')).toBe(false)
  })

  it('scopes history to the unlabelled reporter with the reserved value too', async () => {
    await apiClient.locations.getMyHistory(24, { deviceKind: 'Phone', reporterLabel: null })

    expect(new URL(capturedUrl!).searchParams.get('reporterLabel')).toBe(UNLABELLED_REPORTER)
  })
})
