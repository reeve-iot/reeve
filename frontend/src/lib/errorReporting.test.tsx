import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { render as rtlRender, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { flush } from '@sentry/react'
import { createMemoryRouter, RouterProvider } from 'react-router-dom'
import { ErrorBoundary } from '../components/ErrorBoundary'
import { render } from '../test/render'
import { server } from '../test/server'
import { api } from './http'
import { reportError, reportRouteError, resetErrorReportingForTests, startErrorReporting } from './errorReporting'

const settings = {
  dsn: 'https://public@errors.example.com/7',
  tunnel: '/errors-test',
  environment: 'home',
  release: '3.8.0+abc',
}

interface Envelope {
  url: string
  event: Record<string, unknown>
}

let envelopes: Envelope[]

function serveConfig(errorReporting: unknown, status = 200) {
  server.use(
    http.get('/api/client-config', () =>
      status === 200 ? HttpResponse.json({ errorReporting }) : new HttpResponse(null, { status })),
  )
}

async function readEnvelope(request: Request) {
  const lines = (await request.text()).split('\n').filter(Boolean)
  const eventLine = lines.findIndex((line) => line.includes('"type":"event"'))
  if (eventLine >= 0) envelopes.push({ url: request.url, event: JSON.parse(lines[eventLine + 1]) })
  return new HttpResponse(null, { status: 200 })
}

async function deliverAnythingAccepted() {
  await flush(2000)
}

function Thrower({ message }: { message: string }): never {
  throw new TypeError(message)
}

beforeEach(() => {
  envelopes = []
  server.use(
    http.post('*/errors-test', ({ request }) => readEnvelope(request)),
    http.post('https://errors.example.com/api/7/envelope/', ({ request }) => readEnvelope(request)),
  )
  vi.spyOn(console, 'error').mockImplementation(() => {})
  vi.spyOn(console, 'warn').mockImplementation(() => {})
})

afterEach(async () => {
  await resetErrorReportingForTests()
})

describe('browser error reporting', () => {
  it('sends a boundary-caught error through the tunnel with its component stack, environment and release', async () => {
    serveConfig(settings)
    await startErrorReporting()

    render(<ErrorBoundary><Thrower message="widget broke" /></ErrorBoundary>)

    await waitFor(() => expect(envelopes).toHaveLength(1))
    const [{ url, event }] = envelopes
    expect(new URL(url).pathname).toBe('/errors-test')
    expect(JSON.stringify(event.exception)).toContain('widget broke')
    expect(event.environment).toBe('home')
    expect(event.release).toBe('3.8.0+abc')
    expect(JSON.stringify(event.exception)).toMatch(/React ErrorBoundary TypeError.*Thrower|Thrower.*React ErrorBoundary TypeError/s)
  })

  it('posts straight to the DSN host when no tunnel is set', async () => {
    serveConfig({ ...settings, tunnel: null })
    await startErrorReporting()

    reportError(new Error('direct'))

    await waitFor(() => expect(envelopes).toHaveLength(1))
    expect(envelopes[0].url).toContain('https://errors.example.com/api/7/envelope/')
  })

  it('keeps an error caught before the settings arrive and sends it once they do', async () => {
    serveConfig(settings)
    const starting = startErrorReporting()

    reportError(new Error('early bird'))
    await starting

    await waitFor(() => expect(envelopes).toHaveLength(1))
    expect(JSON.stringify(envelopes[0].event.exception)).toContain('early bird')
  })

  it('sends nothing when the deployment leaves browser reporting off', async () => {
    serveConfig(null)
    reportError(new Error('before'))
    await startErrorReporting()

    reportError(new Error('after'))
    render(<ErrorBoundary><Thrower message="widget broke" /></ErrorBoundary>)

    await deliverAnythingAccepted()
    expect(envelopes).toEqual([])
  })

  it('stays off without breaking startup when the settings cannot be read', async () => {
    serveConfig(null, 500)

    await expect(startErrorReporting()).resolves.toBeUndefined()
    reportError(new Error('lost'))

    await deliverAnythingAccepted()
    expect(envelopes).toEqual([])
  })

  it('reports a route that crashed, tagged with its pattern, and ignores a page that does not exist', async () => {
    serveConfig(settings)
    await startErrorReporting()
    const router = createMemoryRouter(
      [{ path: '/', element: <p>home</p> }, { path: '/devices/:id', element: <Thrower message="route broke" /> }],
      { initialEntries: ['/'] },
    )
    rtlRender(<RouterProvider router={router} onError={reportRouteError} />)

    await router.navigate('/nowhere')
    await deliverAnythingAccepted()
    expect(envelopes).toEqual([])
    await router.navigate('/devices/42')

    await waitFor(() => expect(envelopes).toHaveLength(1))
    expect(JSON.stringify(envelopes[0].event.exception)).toContain('route broke')
    expect(envelopes[0].event.tags).toMatchObject({ route: '/devices/:id' })
  })

  it('adds no trace headers to the application\'s own API calls once reporting is on', async () => {
    serveConfig(settings)
    await startErrorReporting()
    let headers: Headers | undefined
    server.use(http.get('/api/probe', ({ request }) => {
      headers = request.headers
      return HttpResponse.json({})
    }))

    await api.get('/api/probe')

    expect(headers?.has('sentry-trace')).toBe(false)
    expect(headers?.has('baggage')).toBe(false)
  })
})
