import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { CHAT_SINK, MAIL_SINK, REMOVED_SINK, alertPage, statusResponse, wireBox, wireDelivery } from '../../test/systemFixtures'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

beforeAll(async () => {
  seedAdvancedHost()
  serveDelivery()
  await warmUpRoute(
    { path: '/app/system/alerts', user: buildUser(['integrations.manage', 'home.manage'], ['Operator']) },
    (wait) => screen.findByTestId('delivery-fact', {}, wait),
  )
})

function seedAdvancedHost() {
  useViewModeStore.setState({ mode: 'advanced' })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () => HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } })),
    http.get('/api/system/status', () => HttpResponse.json(statusResponse())),
    http.get('/api/alerts', () => HttpResponse.json(alertPage([]))),
  )
}

beforeEach(seedAdvancedHost)

afterEach(() => {
  vi.useRealTimers()
  resetViewModeStore()
})

function open(permissions = ['integrations.manage', 'home.manage'], path = '/app/system/alerts') {
  return renderApp({ path, user: buildUser(permissions, ['Operator']) })
}

function gate() {
  let release = () => {}
  const open = new Promise<void>((resolve) => { release = resolve })
  return { open, release }
}

function serveDelivery(response = wireDelivery()) {
  const saved: unknown[] = []
  server.use(
    http.get('/api/alerts/delivery', () => HttpResponse.json(response)),
    http.put('/api/alerts/delivery', async ({ request }) => {
      const body = await request.json() as { minSeverity: string; sinkInstanceIds: string[] }
      saved.push(body)
      return HttpResponse.json({ ...response, settings: body })
    }),
  )
  return saved
}

describe('Delivery settings box', () => {
  it('says Off while no sink is selected', async () => {
    serveDelivery()

    await open()

    expect(await screen.findByTestId('delivery-fact')).toHaveTextContent('Off')
  })

  it('says how many sinks and from which severity, and when the last delivery failed', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-05-15T12:00:00Z'))
    serveDelivery(wireDelivery({
      settings: { minSeverity: 'Critical', sinkInstanceIds: [MAIL_SINK.id, CHAT_SINK.id] },
      availableSinks: [MAIL_SINK, CHAT_SINK],
      lastFailureAtUtc: new Date(Date.now() - 2 * 3600_000).toISOString(),
    }))

    await open()

    const fact = await screen.findByTestId('delivery-fact')
    expect(fact).toHaveTextContent('2 sinks, from Critical')
    expect(fact).toHaveTextContent(/last failure [A-Z][a-z]{2} \d{1,2}, \d{2}:\d{2}/)
  })

  it('shows a loading state while the settings load', async () => {
    const loaded = gate()
    server.use(http.get('/api/alerts/delivery', async () => { await loaded.open; return HttpResponse.json(wireDelivery()) }))

    await open()

    expect(await screen.findByTestId('delivery-loading')).toBeInTheDocument()
    loaded.release()
    expect(await screen.findByTestId('delivery-fact')).toBeInTheDocument()
  })

  it('reports a failed load as an error with Retry, never as Off', async () => {
    const user = setupUser()
    server.use(http.get('/api/alerts/delivery', () => HttpResponse.json({ title: 'Boom' }, { status: 500 })))

    await open()

    expect(await screen.findByText(/the delivery settings could not be loaded/i)).toBeInTheDocument()
    expect(screen.queryByTestId('delivery-fact')).not.toBeInTheDocument()

    serveDelivery()
    await user.click(screen.getByRole('button', { name: 'Retry' }))
    expect(await screen.findByTestId('delivery-fact')).toHaveTextContent('Off')
  })

  it('saves the chosen severity and sinks, marking a sink that is selected but not running', async () => {
    const user = setupUser()
    const idle = { id: '33333333-3333-4333-8333-333333333333', displayName: 'Pager', running: false, removed: false }
    const saved = serveDelivery(wireDelivery({
      settings: { minSeverity: 'Error', sinkInstanceIds: [idle.id] },
      availableSinks: [MAIL_SINK, idle],
    }))

    await open()
    await user.click(await screen.findByRole('button', { name: /delivery/i }))

    expect(screen.getByRole('checkbox', { name: 'Pager (not running)' })).toBeChecked()
    expect(screen.getByRole('checkbox', { name: 'Email' })).not.toBeChecked()
    const save = screen.getByRole('button', { name: 'Save' })
    expect(save).toBeDisabled()

    await user.click(screen.getByRole('checkbox', { name: 'Email' }))
    await user.click(screen.getByRole('combobox', { name: 'Send alerts from' }))
    await user.click(await screen.findByRole('option', { name: 'Warning' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(saved).toHaveLength(1))
    expect(saved[0]).toEqual({ minSeverity: 'Warning', sinkInstanceIds: [idle.id, MAIL_SINK.id] })
    expect(await screen.findByText('Saved')).toBeInTheDocument()
    expect(screen.getByTestId('delivery-fact')).toHaveTextContent('2 sinks, from Warning')
  })

  it('locks the form while saving', async () => {
    const user = setupUser()
    serveDelivery(wireDelivery({ availableSinks: [MAIL_SINK] }))
    const saving = gate()
    server.use(http.put('/api/alerts/delivery', async () => { await saving.open; return HttpResponse.json(wireDelivery()) }))

    await open()
    await user.click(await screen.findByRole('button', { name: /delivery/i }))
    await user.click(screen.getByRole('checkbox', { name: 'Email' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByRole('button', { name: /saving/i })).toBeDisabled()
    expect(screen.getByRole('checkbox', { name: 'Email' })).toBeDisabled()
    saving.release()
    expect(await screen.findByText('Saved')).toBeInTheDocument()
  })

  it('shows the validation message of a 400 inline and keeps the draft', async () => {
    const user = setupUser()
    serveDelivery(wireDelivery({ availableSinks: [MAIL_SINK] }))
    server.use(http.put('/api/alerts/delivery', () => HttpResponse.json(
      { title: 'Bad Request', status: 400, detail: 'Every sink must be a notification sink instance.' }, { status: 400 },
    )))

    await open()
    await user.click(await screen.findByRole('button', { name: /delivery/i }))
    await user.click(screen.getByRole('checkbox', { name: 'Email' }))
    await user.click(screen.getByRole('button', { name: 'Save' }))

    expect(await screen.findByTestId('delivery-error')).toHaveTextContent('Every sink must be a notification sink instance.')
    expect(screen.getByRole('checkbox', { name: 'Email' })).toBeChecked()
    expect(screen.getByRole('button', { name: 'Save' })).toBeEnabled()
  })

  describe('a selected sink whose plugin instance was deleted', () => {
    const withRemoved = (sinkInstanceIds = [MAIL_SINK.id, REMOVED_SINK.id]) => wireDelivery({
      settings: { minSeverity: 'Error', sinkInstanceIds },
      availableSinks: [MAIL_SINK, REMOVED_SINK],
    })

    it('is shown ticked under a plain label, not named by its id, and is left out of the count', async () => {
      const user = setupUser()
      serveDelivery(withRemoved())

      await open()
      expect(await screen.findByTestId('delivery-fact')).toHaveTextContent('1 sink, from Error')
      await user.click(screen.getByRole('button', { name: /delivery/i }))

      const removed = screen.getByRole('checkbox', { name: /removed notification sink/i })
      expect(removed).toBeChecked()
      expect(removed).toBeEnabled()
      expect(screen.getByTestId('removed-sink-id')).toHaveTextContent(REMOVED_SINK.id)
    })

    it('reads Off when it is the only selection', async () => {
      serveDelivery(withRemoved([REMOVED_SINK.id]))

      await open()

      expect(await screen.findByTestId('delivery-fact')).toHaveTextContent('Off')
    })

    it('is dropped by unticking it and saving, and then cannot be ticked again', async () => {
      const user = setupUser()
      const saved = serveDelivery(withRemoved())
      server.use(http.put('/api/alerts/delivery', async ({ request }) => {
        const body = await request.json() as { minSeverity: string; sinkInstanceIds: string[] }
        saved.push(body)
        return HttpResponse.json(wireDelivery({ settings: body, availableSinks: [MAIL_SINK] }))
      }))

      await open()
      await user.click(await screen.findByRole('button', { name: /delivery/i }))
      await user.click(screen.getByRole('checkbox', { name: /removed notification sink/i }))

      expect(screen.getByRole('checkbox', { name: /removed notification sink/i })).not.toBeChecked()
      expect(screen.getByRole('checkbox', { name: /removed notification sink/i })).toBeDisabled()
      await user.click(screen.getByRole('button', { name: 'Save' }))

      await waitFor(() => expect(saved).toHaveLength(1))
      expect(saved[0]).toEqual({ minSeverity: 'Error', sinkInstanceIds: [MAIL_SINK.id] })
      expect(await screen.findByText('Saved')).toBeInTheDocument()
      expect(screen.queryByRole('checkbox', { name: /removed notification sink/i })).not.toBeInTheDocument()
    })

    it('stays dropped, and cannot be re-selected, while another sink is toggled', async () => {
      const user = setupUser()
      const saved = serveDelivery(withRemoved())

      await open()
      await user.click(await screen.findByRole('button', { name: /delivery/i }))
      await user.click(screen.getByRole('checkbox', { name: /removed notification sink/i }))
      await user.click(screen.getByRole('checkbox', { name: 'Email' }))
      await user.click(screen.getByRole('checkbox', { name: 'Email' }))

      expect(screen.getByRole('checkbox', { name: /removed notification sink/i })).not.toBeChecked()
      expect(screen.getByRole('checkbox', { name: /removed notification sink/i })).toBeDisabled()
      await user.click(screen.getByRole('button', { name: 'Save' }))
      await waitFor(() => expect(saved).toHaveLength(1))
      expect(saved[0]).toEqual({ minSeverity: 'Error', sinkInstanceIds: [MAIL_SINK.id] })
    })

    it('still says nothing can be sent when no running sink exists', async () => {
      const user = setupUser()
      serveDelivery(wireDelivery({ settings: { minSeverity: 'Error', sinkInstanceIds: [REMOVED_SINK.id] }, availableSinks: [REMOVED_SINK] }))

      await open()
      await user.click(await screen.findByRole('button', { name: /delivery/i }))

      expect(screen.getByText(/no notification sink is running/i)).toBeInTheDocument()
      expect(screen.getByRole('checkbox', { name: /removed notification sink/i })).toBeChecked()
    })
  })

  it('is not shown, and not requested, without home.manage', async () => {
    let asked = false
    server.use(http.get('/api/alerts/delivery', () => { asked = true; return HttpResponse.json(wireDelivery()) }))

    await open(['integrations.manage'])

    expect(await screen.findByTestId('alerts-empty')).toBeInTheDocument()
    expect(screen.queryByTestId('delivery-box')).not.toBeInTheDocument()
    expect(asked).toBe(false)
  })

  it('shows the refusal when the server answers 403', async () => {
    server.use(http.get('/api/alerts/delivery', () => HttpResponse.json({ title: 'Forbidden', detail: 'alert delivery requires home.manage' }, { status: 403 })))

    await open()

    expect(await screen.findByText(/the delivery settings could not be loaded/i)).toBeInTheDocument()
    expect(screen.queryByTestId('delivery-fact')).not.toBeInTheDocument()
  })

  it('stays off the Overview even though the status endpoint reports it', async () => {
    server.use(http.get('/api/system/status', () => HttpResponse.json(statusResponse({
      boxes: [wireBox('delivery', 'Ok', 'Off'), wireBox('cluster', 'Ok', '1 replica running')],
    }))))
    serveDelivery()

    await open(['integrations.manage', 'home.manage'], '/app/system')

    expect(await screen.findByTestId('box-cluster')).toBeInTheDocument()
    expect(screen.queryByTestId('box-delivery')).not.toBeInTheDocument()
  })
})
