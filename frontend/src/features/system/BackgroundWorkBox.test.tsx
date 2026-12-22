import { screen, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { beforeEach, describe, expect, it } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { buildUser } from '../../test/fixtures'
import { renderApp } from '../../test/render'
import { server } from '../../test/server'
import { alertPage, statusResponse, wireBox, wireReplica } from '../../test/systemFixtures'

function wireStep(overrides: Record<string, unknown>) {
  return { name: 'catalogue', running: false, lastSuccessAtUtc: null, failingSinceUtc: null, lastError: null, nextDueAtUtc: null, ...overrides }
}

function serve(steps: Record<string, unknown>[]) {
  server.use(http.get('/api/system/background-work', () => HttpResponse.json({ steps })))
}

async function open() {
  await renderApp({ path: '/app/system/cluster', user: buildUser(['integrations.manage', 'home.manage'], ['Operator']) })
  return screen.findByRole('region', { name: 'Background work' })
}

beforeEach(() => {
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () => HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } })),
    http.get('/api/alerts', () => HttpResponse.json(alertPage([]))),
    http.get('/api/system/status', () => HttpResponse.json(statusResponse({ boxes: [wireBox('cluster', 'Ok', '1 replica', { replicas: [wireReplica()] })] }))),
  )
})

describe('Background work box', () => {
  it('shows each piece of work in plain words with its state', async () => {
    serve([
      wireStep({ name: 'catalogue', lastSuccessAtUtc: '2026-05-22T09:30:00Z', nextDueAtUtc: '2026-05-22T09:31:00Z' }),
      wireStep({ name: 'discovery-scan', running: true }),
      wireStep({ name: 'media-paths' }),
    ])

    const box = await open()

    const catalogue = await within(box).findByRole('row', { name: /Sync the repositories/ })
    expect(within(catalogue).getByText('Fine')).toBeInTheDocument()
    expect(within(within(box).getByRole('row', { name: /Scan the network/ })).getByText('Running')).toBeInTheDocument()
    const waiting = within(box).getByRole('row', { name: /Remove unused camera streams/ })
    expect(within(waiting).getByText('Waiting')).toBeInTheDocument()
    expect(within(waiting).getByText('Not yet')).toBeInTheDocument()
  })

  it('shows the last error of work that is failing', async () => {
    serve([wireStep({ name: 'audit-retention', failingSinceUtc: '2026-05-22T08:00:00Z', lastError: 'no space left' })])

    const box = await open()

    const row = await within(box).findByRole('row', { name: /Delete old audit entries/ })
    expect(within(row).getByText('Failing')).toBeInTheDocument()
    expect(within(row).getByText(/no space left/)).toBeInTheDocument()
  })

  it('names a piece of work it has no words for by its own name', async () => {
    serve([wireStep({ name: 'something-new' })])

    const box = await open()

    expect(await within(box).findByRole('row', { name: /something-new/ })).toBeInTheDocument()
  })

  it('says why the background work could not be loaded', async () => {
    server.use(http.get('/api/system/background-work', () => HttpResponse.json({ title: 'Unavailable', detail: 'The replica is still starting.' }, { status: 503 })))

    const box = await open()

    expect(await within(box).findByText(/The replica is still starting/, {}, { timeout: 5000 })).toBeInTheDocument()
  })
})
