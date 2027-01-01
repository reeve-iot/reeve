import { act, screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupServer } from 'msw/node'
import { afterAll, afterEach, beforeAll, describe, expect, it } from 'vitest'
import { queryClient } from '../../../../lib/queryClient'
import { queryKeys } from '../../../../lib/queryKeys'
import { render } from '../../../../test/render'
import { flushPending } from '../../../../test/settle'
import { admittedInWarnMode, TOO_OLD_MESSAGE, tooOld } from '../../../../test/widgetSdk'
import type { CustomWidget } from '../../types'
import { CustomWidgetRunner } from './CustomWidgetRunner'

const server = setupServer()
const requests: string[] = []

beforeAll(() => {
  server.listen({ onUnhandledRequest: 'bypass' })
  server.events.on('request:start', ({ request }) => requests.push(new URL(request.url).pathname))
})
afterEach(() => {
  server.resetHandlers()
  queryClient.clear()
  requests.length = 0
})
afterAll(() => server.close())

const widget: CustomWidget = {
  id: 'w1',
  type: 'custom',
  label: 'Custom Widget',
  installationId: 'inst-1',
  repositoryId: 'repo-1',
  catalogWidgetId: 'energy-flow',
  config: {},
  dataBindings: {},
}

const COMPATIBILITY = '/api/widgets/installed/inst-1/compatibility'

function manifest(extra: Record<string, unknown>) {
  return http.get('/api/widgets/installed/inst-1/manifest', () =>
    HttpResponse.json({ id: 'energy-flow', version: '1.0.0', displayName: 'Energy Flow', ...extra }),
  )
}

const frame = () => screen.queryByTitle('Energy Flow')

describe('CustomWidgetRunner and the SDK a widget needs', () => {
  it('says why instead of running a widget that does not fit', async () => {
    server.use(
      manifest({ minSdkVersion: '2.5.0' }),
      http.get(COMPATIBILITY, () => HttpResponse.json({ sdkCompatibility: tooOld })),
    )

    render(<CustomWidgetRunner widget={widget} />)

    expect(await screen.findByText(TOO_OLD_MESSAGE)).toBeInTheDocument()
    expect(screen.getByText('Needs a newer Reeve backend')).toBeInTheDocument()
    expect(frame()).not.toBeInTheDocument()
  })

  it('creates no frame before the verdict is known', async () => {
    let asked: () => void = () => {}
    const request = new Promise<void>((resolve) => {
      asked = resolve
    })
    let answer: () => void = () => {}
    const held = new Promise<void>((resolve) => {
      answer = resolve
    })
    server.use(
      manifest({ minSdkVersion: '2.0.0' }),
      http.get(COMPATIBILITY, async () => {
        asked()
        await held
        return HttpResponse.json({ sdkCompatibility: { ...tooOld, compatible: true, reason: null, message: null } })
      }),
    )

    render(<CustomWidgetRunner widget={widget} />)
    await request

    expect(frame()).not.toBeInTheDocument()
    expect(screen.getByRole('progressbar')).toBeInTheDocument()
    answer()
    expect(await screen.findByTitle('Energy Flow')).toBeInTheDocument()
  })

  it('runs a widget admitted in Warn mode', async () => {
    server.use(
      manifest({ minSdkVersion: '2.5.0' }),
      http.get(COMPATIBILITY, () => HttpResponse.json({ sdkCompatibility: admittedInWarnMode })),
    )

    render(<CustomWidgetRunner widget={widget} />)

    expect(await screen.findByTitle('Energy Flow')).toBeInTheDocument()
    expect(screen.queryByText(TOO_OLD_MESSAGE)).not.toBeInTheDocument()
    expect(requests).toContain(COMPATIBILITY)
  })

  it('asks for no verdict when the widget names no SDK', async () => {
    server.use(manifest({}))

    render(<CustomWidgetRunner widget={widget} />)

    expect(await screen.findByTitle('Energy Flow')).toBeInTheDocument()
    expect(requests).not.toContain(COMPATIBILITY)
  })

  it('treats a verdict that cannot be read like a manifest that cannot be read', async () => {
    server.use(
      manifest({ minSdkVersion: '2.0.0' }),
      http.get(COMPATIBILITY, () => new HttpResponse(null, { status: 404 })),
    )

    render(<CustomWidgetRunner widget={widget} />)

    expect(await screen.findByText('Failed to load widget manifest', undefined, { timeout: 5000 })).toBeInTheDocument()
    expect(frame()).not.toBeInTheDocument()
  })

  it.each(['manifest', 'compatibility'])('keeps a running widget when the %s cannot be read again', async (failing) => {
    server.use(
      manifest({ minSdkVersion: '2.0.0' }),
      http.get(COMPATIBILITY, () => HttpResponse.json({ sdkCompatibility: null })),
    )
    render(<CustomWidgetRunner widget={widget} />)
    const running = await screen.findByTitle('Energy Flow')

    server.use(http.get(`/api/widgets/installed/inst-1/${failing}`, () => new HttpResponse(null, { status: 500 })))
    await act(() => queryClient.invalidateQueries({ queryKey: queryKeys.widgetInstalled }))
    await act(() => flushPending())

    expect(queryClient.getQueryCache().findAll({ queryKey: queryKeys.widgetInstalled }).some((q) => q.state.error)).toBe(true)
    expect(screen.getByTitle('Energy Flow')).toBe(running)
    expect(screen.queryByText('Failed to load widget manifest')).not.toBeInTheDocument()
  }, 15_000)
})
