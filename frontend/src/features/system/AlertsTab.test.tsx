import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { alertPage, statusResponse, wireAlert } from '../../test/systemFixtures'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

beforeAll(async () => {
  seedAdvancedHost()
  const alert = wireAlert({ message: 'Bridge unreachable.' })
  serveList([alert])
  await warmUpRoute(
    { path: '/app/system/alerts', user: buildUser(['integrations.manage'], ['Operator']) },
    (wait) => screen.findByTestId(`alert-item-${alert.id}`, {}, wait),
  )
})

function seedAdvancedHost() {
  useViewModeStore.setState({ mode: 'advanced' })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () => HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } })),
    http.get('/api/system/status', () => HttpResponse.json(statusResponse())),
  )
}

beforeEach(seedAdvancedHost)

afterEach(() => {
  resetViewModeStore()
})

function serveList(items: Record<string, unknown>[], total = items.length) {
  const asked: URLSearchParams[] = []
  server.use(
    http.get('/api/alerts', ({ request }) => {
      const params = new URL(request.url).searchParams
      if (Number(params.get('limit')) < 100) return HttpResponse.json(alertPage([]))
      asked.push(params)
      return HttpResponse.json(alertPage(items, total))
    }),
  )
  return asked
}

function open(path = '/app/system/alerts') {
  return renderApp({ path, user: buildUser(['integrations.manage'], ['Operator']) })
}

const lastQuestion = (asked: URLSearchParams[]) => asked[asked.length - 1]

describe('Alerts tab', () => {
  it('lists what needs attention by default', async () => {
    const alert = wireAlert({ message: 'Bridge unreachable.' })
    const asked = serveList([alert])

    await open()

    const item = await screen.findByTestId(`alert-item-${alert.id}`)
    expect(item).toHaveTextContent('Bridge unreachable.')
    expect(lastQuestion(asked).get('needsAttention')).toBe('true')
    expect(lastQuestion(asked).get('state')).toBe('Open')
    expect(screen.getByRole('button', { name: 'Needs attention' })).toHaveAttribute('aria-pressed', 'true')
  })

  it('says Nothing needs attention when the list is empty', async () => {
    serveList([])

    await open()

    expect(await screen.findByTestId('alerts-empty')).toHaveTextContent('Nothing needs attention')
  })

  it('shows a loading state, then the list', async () => {
    const alert = wireAlert()
    let release: () => void = () => {}
    const held = new Promise<void>((resolve) => { release = resolve })
    server.use(http.get('/api/alerts', async () => { await held; return HttpResponse.json(alertPage([alert])) }))

    await open()

    expect(await screen.findByTestId('alerts-loading')).toBeInTheDocument()
    release()
    expect(await screen.findByTestId(`alert-item-${alert.id}`)).toBeInTheDocument()
  })

  it('reports a failed request as an error with Retry, never as an empty list', async () => {
    const user = setupUser()
    server.use(http.get('/api/alerts', () => HttpResponse.json({ title: 'Boom' }, { status: 500 })))

    await open()

    expect(await screen.findByText(/the alerts could not be loaded/i)).toBeInTheDocument()
    expect(screen.queryByTestId('alerts-empty')).not.toBeInTheDocument()

    const alert = wireAlert({ message: 'Back again.' })
    serveList([alert])
    await user.click(screen.getByRole('button', { name: 'Retry' }))
    expect(await screen.findByTestId(`alert-item-${alert.id}`)).toHaveTextContent('Back again.')
  })

  it('opens already narrowed to the area in the address', async () => {
    const asked = serveList([wireAlert()])

    await open('/app/system/alerts?box=PluginsAndWorkloads')

    await waitFor(() => expect(asked.length).toBeGreaterThan(0))
    expect(lastQuestion(asked).get('box')).toBe('PluginsAndWorkloads')
    expect(screen.getByRole('combobox', { name: /area/i })).toHaveTextContent('Plugins & workloads')
  })

  it('asks for the alerts of the chosen state', async () => {
    const user = setupUser()
    const asked = serveList([])

    await open()
    await screen.findByTestId('alerts-empty')

    await user.click(screen.getByRole('button', { name: 'Resolved' }))
    await waitFor(() => expect(lastQuestion(asked).get('state')).toBe('Resolved'))
    expect(await screen.findByTestId('alerts-empty')).toHaveTextContent('No resolved alerts')

    await user.click(screen.getByRole('button', { name: 'Acknowledged' }))
    await waitFor(() => expect(lastQuestion(asked).get('needsAttention')).toBe('false'))
    expect(lastQuestion(asked).get('suppressed')).toBe('false')
  })

  it('asks the server for each view and shows exactly the rows it answers, whatever their suppressions', async () => {
    const user = setupUser()
    const suppression = { severity: 'Error', untilUtc: null, setAtUtc: '2026-05-22T10:00:00Z', setBy: null, note: null }
    const snoozed = wireAlert({ message: 'Snoozed one.', suppressed: true, needsAttention: false, suppressions: [{ ...suppression, mode: 'Snoozed', untilUtc: '2026-12-01T00:00:00Z' }] })
    const silenced = wireAlert({ message: 'Silenced one.', suppressed: true, needsAttention: false, suppressions: [{ ...suppression, mode: 'Silenced' }] })
    const asked: URLSearchParams[] = []
    server.use(
      http.get('/api/alerts', ({ request }) => {
        const params = new URL(request.url).searchParams
        if (Number(params.get('limit')) < 100) return HttpResponse.json(alertPage([]))
        asked.push(params)
        return HttpResponse.json(alertPage(params.get('suppression') === 'Silenced' ? [silenced] : [snoozed]))
      }),
    )

    await open('/app/system/alerts?filter=snoozed')
    expect(await screen.findByText('Snoozed one.')).toBeInTheDocument()
    expect(lastQuestion(asked).get('suppression')).toBe('Snoozed')

    await user.click(screen.getByRole('button', { name: 'Silenced' }))
    expect(await screen.findByText('Silenced one.')).toBeInTheDocument()
    expect(screen.queryByText('Snoozed one.')).not.toBeInTheDocument()
    expect(lastQuestion(asked).get('suppression')).toBe('Silenced')
    expect(screen.queryByTestId('alerts-truncated')).not.toBeInTheDocument()
  })

  it('asks for information entries by severity ceiling and counts the page against the server total', async () => {
    const info = Array.from({ length: 3 }, (_, index) => wireAlert({ severity: 'Info', message: `Info ${index}.`, needsAttention: false }))
    const asked = serveList(info, 130)

    await open('/app/system/alerts?filter=information')

    expect(await screen.findByText('Info 0.')).toBeInTheDocument()
    expect(lastQuestion(asked).get('maxSeverity')).toBe('Info')
    expect(lastQuestion(asked).get('needsAttention')).toBe('false')
    expect(screen.getAllByTestId(/^alert-item-/)).toHaveLength(3)
    expect(screen.getByTestId('alerts-truncated')).toHaveTextContent('Showing 3 of 130')
  })

  it('says nothing is there when the server answers no rows for a view, with no footer', async () => {
    serveList([])

    await open('/app/system/alerts?filter=information')

    expect(await screen.findByTestId('alerts-empty')).toHaveTextContent('No information entries')
    expect(screen.queryByTestId('alerts-truncated')).not.toBeInTheDocument()
  })

  it('offers Repair only on an alert with a repair flow that the viewer may act on', async () => {
    const repairable = wireAlert({ repairFlowId: 'reauth', message: 'Token expired.' })
    const readOnly = wireAlert({ repairFlowId: 'reauth', canAct: false, message: 'Read only.' })
    const plain = wireAlert({ message: 'No flow.' })
    serveList([repairable, readOnly, plain])

    await open()

    await screen.findByText('Token expired.')
    expect(screen.getByTestId(`alert-${repairable.id}-repair`)).toBeInTheDocument()
    expect(screen.queryByTestId(`alert-${readOnly.id}-repair`)).not.toBeInTheDocument()
    expect(screen.queryByTestId(`alert-${plain.id}-repair`)).not.toBeInTheDocument()
  })

  it('starts the repair flow of the alert the viewer picked', async () => {
    const user = setupUser()
    const alert = wireAlert({ repairFlowId: 'reauth', message: 'Token expired.' })
    serveList([alert])
    let started: string | null = null
    server.use(
      http.post('/api/alerts/:id/repair/start', ({ params }) => {
        started = String(params.id)
        return HttpResponse.json({
          flowId: 'flow-1',
          step: { id: 'confirm', mode: 'InfoMessage', title: 'Confirm', description: 'Go on.', fields: [], allowBack: false },
        })
      }),
    )

    await open()
    await user.click(await screen.findByTestId(`alert-${alert.id}-repair`))

    await waitFor(() => expect(started).toBe(alert.id))
  })

  it('says how many are shown and loads more on request', async () => {
    const user = setupUser()
    const asked = serveList(Array.from({ length: 3 }, () => wireAlert()), 250)

    await open()

    expect(await screen.findByTestId('alerts-truncated')).toHaveTextContent('Showing 3 of 250')
    await user.click(screen.getByRole('button', { name: 'Show more' }))
    await waitFor(() => expect(lastQuestion(asked).get('limit')).toBe('200'))
  })

  it('shows a link to the documentation when the backend gives one, and no dead link when it gives none', async () => {
    const withDocs = wireAlert({ message: 'Has docs.', docsUrl: 'https://example.com/guide' })
    const without = wireAlert({ message: 'No docs.' })
    serveList([withDocs, without])

    await open()

    const item = await screen.findByTestId(`alert-item-${withDocs.id}`)
    expect(within(item).getByRole('link', { name: 'Documentation' })).toHaveAttribute('href', 'https://example.com/guide')
    expect(within(screen.getByTestId(`alert-item-${without.id}`)).queryByRole('link', { name: 'Documentation' })).not.toBeInTheDocument()
  })

  it('marks a past event as waiting to be acknowledged', async () => {
    const alert = wireAlert({ lifecycle: 'Event', active: false, message: 'Automation disabled.' })
    serveList([alert])

    await open()

    expect(await screen.findByText(/past event: acknowledge to close/i)).toBeInTheDocument()
  })

  it('renders a plugin fix hint as Markdown without letting it inject markup', async () => {
    const alert = wireAlert({ fixHint: 'Re-authorise **now** at [the portal](https://example.com/portal).<img src=x onerror="alert(1)"><script>alert(2)</script>' })
    serveList([alert])

    await open()

    const hint = await screen.findByTestId(`alert-${alert.id}-hint`)
    expect(hint.querySelector('strong')).toHaveTextContent('now')
    expect(hint.querySelector('a')).toHaveAttribute('href', 'https://example.com/portal')
    expect(hint.querySelector('img')).toBeNull()
    expect(hint.querySelector('script')).toBeNull()
  })

  it('names the plugin that raised an alert and the code it used', async () => {
    const named = wireAlert({ parameters: { code: 'node-lost' }, pluginInstanceId: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa' })
    serveList([named])
    server.use(
      http.get('/api/plugins/instances', () => HttpResponse.json([
        { id: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa', pluginTypeId: 'stub', pluginDisplayName: 'Stub Bridge', displayName: 'Stub', isEnabled: true,
          healthStatus: 'Healthy', lastSuccessfulCheckAtUtc: null, healthMessage: null, createdAtUtc: '2026-05-22T10:00:00Z', config: {},
          signatureStatus: 0 },
      ])),
    )

    await open()

    await waitFor(() => expect(screen.getByTestId(`alert-${named.id}-attribution`)).toHaveTextContent('Raised by Stub Bridge · node-lost'))
  })

  it('shows the code of a plugin alert even when the plugin list is forbidden', async () => {
    const alert = wireAlert({ parameters: { code: 'node-lost' }, pluginInstanceId: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa' })
    serveList([alert])
    server.use(http.get('/api/plugins/instances', () => new HttpResponse(null, { status: 403 })))

    await open()

    await waitFor(() => expect(screen.getByTestId(`alert-${alert.id}-attribution`)).toHaveTextContent('node-lost'))
  })

  it('shows how often an alert recurred', async () => {
    const alert = wireAlert({ kind: 'egress.denied', lifecycle: 'Event', occurrenceCount: 10 })
    serveList([alert])

    await open()

    expect(await screen.findByTestId(`alert-${alert.id}-count`)).toHaveTextContent('×10')
  })
})
