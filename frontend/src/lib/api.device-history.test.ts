import { describe, it, expect, beforeAll, afterAll, beforeEach } from 'vitest'
import { http, HttpResponse } from 'msw'
import { setupServer } from 'msw/node'
import { apiClient } from './api'

let capturedUrl: string | null = null

const historyResponse = {
  deviceId: '00000000-0000-4000-8000-0000000000bb',
  fromUtc: '2026-06-01T00:00:00Z',
  toUtc: '2026-06-02T00:00:00Z',
  telemetry: [],
  stateEvents: [],
}

const server = setupServer(
  http.get('/api/devices/:id/history', ({ request }) => {
    capturedUrl = request.url
    return HttpResponse.json(historyResponse)
  }),
)

beforeAll(() => server.listen({ onUnhandledFrame: 'error' }))
afterAll(() => server.close())
beforeEach(() => {
  capturedUrl = null
})

describe('apiClient.devices.getHistory (range window wire contract)', () => {
  it('serialises the range window (fromUtc/toUtc/limit) and metricName into the query string', async () => {
    await apiClient.devices.getHistory('dev-1', 'sensor.power', {
      fromUtc: '2026-06-01T00:00:00Z',
      toUtc: '2026-06-02T00:00:00Z',
      limit: 50,
    })

    const url = new URL(capturedUrl!)
    expect(url.pathname).toBe('/api/devices/dev-1/history')
    expect(url.searchParams.get('metricName')).toBe('sensor.power')
    expect(url.searchParams.get('fromUtc')).toBe('2026-06-01T00:00:00Z')
    expect(url.searchParams.get('toUtc')).toBe('2026-06-02T00:00:00Z')
    expect(url.searchParams.get('limit')).toBe('50')
  })

  it('omits range params when no range is given (backend default window applies)', async () => {
    await apiClient.devices.getHistory('dev-1', 'sensor.power')

    const url = new URL(capturedUrl!)
    expect(url.searchParams.get('metricName')).toBe('sensor.power')
    expect(url.searchParams.has('fromUtc')).toBe(false)
    expect(url.searchParams.has('toUtc')).toBe(false)
    expect(url.searchParams.has('limit')).toBe(false)
  })

  it('asks the backend to leave the telemetry out only when the caller says so', async () => {
    await apiClient.devices.getHistory('dev-1', undefined, { includeTelemetry: false })

    expect(new URL(capturedUrl!).searchParams.get('includeTelemetry')).toBe('false')

    await apiClient.devices.getHistory('dev-1', undefined, { includeTelemetry: true })

    expect(new URL(capturedUrl!).searchParams.has('includeTelemetry')).toBe(false)
  })
})
