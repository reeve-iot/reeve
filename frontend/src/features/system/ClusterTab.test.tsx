import { act, screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { alertPage, statusResponse, wireAlert, wireBox, wireReplica } from '../../test/systemFixtures'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

const OPERATOR = ['integrations.manage', 'home.manage']

beforeAll(async () => {
  seedAdvancedHost()
  serveCluster([current], 'Attention')
  server.use(http.get('/api/alerts', ({ request }) => HttpResponse.json(alertPage(new URL(request.url).searchParams.get('box') === 'Cluster'
    ? [wireAlert({ kind: 'cluster.test', box: 'Cluster', severity: 'Warning', lifecycle: 'Event', message: 'Something in the cluster needs a look.' })]
    : []))))
  await warmUpRoute(
    { path: '/app/system/cluster', user: buildUser(OPERATOR, ['Operator']) },
    (wait) => screen.findByRole('region', { name: 'Alerts' }, wait),
  )
})

function seedAdvancedHost() {
  useViewModeStore.setState({ mode: 'advanced' })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () => HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } })),
    http.get('/api/alerts', () => HttpResponse.json(alertPage([]))),
  )
}

beforeEach(seedAdvancedHost)

afterEach(() => {
  resetViewModeStore()
})

const current = wireReplica({ replicaId: 'reeve-0', isCurrent: true })
const sibling = wireReplica({ replicaId: 'reeve-1', address: '10.0.0.11' })

function serveCluster(replicas: Record<string, unknown>[], state: 'Ok' | 'Attention' = 'Ok') {
  server.use(http.get('/api/system/status', () => HttpResponse.json(statusResponse({
    boxes: [wireBox('cluster', state, `${replicas.length} replicas`, { replicas })],
  }))))
}

function open(permissions = OPERATOR) {
  return renderApp({ path: '/app/system/cluster', user: buildUser(permissions, ['Operator']) })
}

function gate() {
  let release = () => {}
  const open = new Promise<void>((resolve) => { release = resolve })
  return { open, release }
}

const row = (id: string) => screen.findByTestId(`replica-${id}`)

describe('Cluster tab · alerts', () => {
  it('shows an open alert of the cluster above the replicas', async () => {
    serveCluster([current], 'Attention')
    server.use(http.get('/api/alerts', ({ request }) => HttpResponse.json(alertPage(new URL(request.url).searchParams.get('box') === 'Cluster'
      ? [wireAlert({ kind: 'cluster.test', box: 'Cluster', severity: 'Warning', lifecycle: 'Event', message: 'Something in the cluster needs a look.' })]
      : []))))

    await open()

    const alerts = await screen.findByRole('region', { name: 'Alerts' })
    expect(within(alerts).getByText(/needs a look/)).toBeInTheDocument()
    expect(within(alerts).getByRole('link', { name: 'Alerts' })).toHaveAttribute('href', '/app/system/alerts?box=Cluster')
    expect(await row('reeve-0')).toBeInTheDocument()
  })

  it('shows no alerts section when the cluster has no open alert', async () => {
    serveCluster([current])

    await open()

    await row('reeve-0')
    expect(screen.queryByRole('region', { name: 'Alerts' })).not.toBeInTheDocument()
  })

  it('says the alerts could not be read, and still lists the replicas', async () => {
    serveCluster([current], 'Attention')
    server.use(http.get('/api/alerts', () => HttpResponse.json({ title: 'Down' }, { status: 500 })))

    await open()

    expect(await screen.findByText(/The alerts could not be loaded/)).toBeInTheDocument()
    expect(await row('reeve-0')).toBeInTheDocument()
  })
})

describe('Cluster tab · replicas', () => {
  it('shows one replica as a single card without telling it apart from others', async () => {
    serveCluster([current])

    await open()

    const card = await row('reeve-0')
    expect(card).toHaveTextContent(/build 5\.4\.1 · 192\.0\.2\.10 · started May 2[12]/)
    expect(card).not.toHaveTextContent('this one')
    expect(card).not.toHaveTextContent('Did not answer')
    expect(screen.getAllByTestId(/^replica-/)).toHaveLength(1)
    expect(screen.queryByText(/different builds/)).not.toBeInTheDocument()
  })

  it('marks the replica that serves the page and the one that did not answer', async () => {
    serveCluster([current, { ...sibling, answered: false }], 'Attention')

    await open()

    expect(await row('reeve-0')).toHaveTextContent('this one')
    expect(await row('reeve-0')).not.toHaveTextContent('Did not answer')
    expect(await row('reeve-1')).toHaveTextContent('Did not answer')
    expect(await row('reeve-1')).not.toHaveTextContent('this one')
    expect(within(await row('reeve-1')).getByRole('button', { name: 'Restart' })).toBeEnabled()
  })

  it('says an upgrade is under way while the builds differ', async () => {
    serveCluster([current, { ...sibling, build: '5.5.0' }])

    await open()

    expect(await screen.findByText('Replicas run different builds; an upgrade is under way.')).toBeInTheDocument()
    expect(await row('reeve-1')).toHaveTextContent('build 5.5.0')
  })

  it('says nothing about builds while they agree', async () => {
    serveCluster([current, sibling])

    await open()

    await row('reeve-1')
    expect(screen.queryByText(/different builds/)).not.toBeInTheDocument()
  })

  it('shows a replica that joins while the tab stays open', async () => {
    vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
    try {
      serveCluster([current])
      await open()
      await row('reeve-0')

      serveCluster([current, sibling])
      await act(async () => { await vi.advanceTimersByTimeAsync(10_000) })

      expect(await row('reeve-1')).toBeInTheDocument()
    } finally {
      vi.useRealTimers()
    }
  })

  it('keeps the replicas on screen when a refresh fails', async () => {
    serveCluster([current])
    await open()
    await row('reeve-0')

    server.use(http.get('/api/system/status', () => HttpResponse.json({ title: 'Down' }, { status: 500 })))
    await act(async () => { await queryClient.invalidateQueries({ queryKey: queryKeys.systemStatus }) })

    expect(await screen.findByText(/system status could not be loaded/i)).toBeInTheDocument()
    expect(screen.getByTestId('replica-reeve-0')).toBeInTheDocument()
  })

  it('keeps the replicas visible and disables Restart with the notice while host operations is off', async () => {
    serveCluster([current])

    await renderApp({
      path: '/app/system/cluster',
      user: buildUser(OPERATOR, ['Operator'], { matterBridge: true, managedFeatures: [], hostOperations: false }),
    })

    expect(await screen.findByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(within(await row('reeve-0')).getByRole('button', { name: 'Restart' })).toBeDisabled()
  })

  it('restarts the replica of the card after a confirmation, and says which replica answered', async () => {
    const user = setupUser()
    const asked: unknown[] = []
    serveCluster([current, sibling])
    server.use(http.post('/api/system/replicas/:id/restart', async ({ params, request }) => {
      asked.push({ id: params.id, body: await request.json() })
      return HttpResponse.json({ replicaId: 'reeve-1', isCurrent: false }, { status: 202 })
    }))

    await open()
    await user.click(within(await row('reeve-1')).getByRole('button', { name: 'Restart' }))
    expect(asked).toEqual([])
    expect(screen.getByTestId('cluster-confirm-text')).toHaveTextContent('reeve-1')
    await user.click(screen.getByTestId('cluster-confirm-button'))

    expect(await screen.findByTestId('restart-acknowledged')).toHaveTextContent('reeve-1')
    expect(asked).toEqual([{ id: 'reeve-1', body: { confirm: true } }])
  })

  it('restarts nothing when the confirmation is cancelled', async () => {
    const user = setupUser()
    let called = false
    serveCluster([current])
    server.use(http.post('/api/system/replicas/:id/restart', () => { called = true; return HttpResponse.json({}, { status: 202 }) }))

    await open()
    await user.click(within(await row('reeve-0')).getByRole('button', { name: 'Restart' }))
    await user.click(await screen.findByRole('button', { name: 'Cancel' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(called).toBe(false)
    expect(screen.queryByTestId('restart-acknowledged')).not.toBeInTheDocument()
  })

  it.each([
    { status: 404, errorCode: 'REPLICA_NOT_RUNNING', message: 'This replica is no longer running.' },
    { status: 503, errorCode: 'REPLICA_NO_ANSWER', message: 'It did not answer. It may already be restarting.' },
    { status: 500, errorCode: undefined, message: 'Boom' },
  ])('says why a restart failed with $status $errorCode and reads the replicas again', async ({ status, errorCode, message }) => {
    const user = setupUser()
    serveCluster([current, sibling])
    server.use(http.post('/api/system/replicas/:id/restart', () => {
      serveCluster([current])
      return HttpResponse.json({ title: 'Boom', status, errorCode }, { status })
    }))

    await open()
    await user.click(within(await row('reeve-1')).getByRole('button', { name: 'Restart' }))
    await user.click(screen.getByTestId('cluster-confirm-button'))

    const error = await screen.findByTestId('cluster-action-error')
    expect(error).toHaveTextContent('Replica reeve-1')
    expect(error).toHaveTextContent(message)
    expect(screen.queryByTestId('restart-acknowledged')).not.toBeInTheDocument()
    await waitFor(() => expect(screen.queryByTestId('replica-reeve-1')).not.toBeInTheDocument())
  })

  it('says no replica is known rather than showing an empty table', async () => {
    serveCluster([])

    await open()

    expect(await screen.findByText(/no replicas are known/i)).toBeInTheDocument()
  })
})

describe('Cluster tab · states and permissions', () => {
  it('shows a loading state while the status is read', async () => {
    const status = gate()
    server.use(http.get('/api/system/status', async () => {
      await status.open
      return HttpResponse.json(statusResponse({ boxes: [wireBox('cluster', 'Ok', '1 replicas', { replicas: [current] })] }))
    }))

    await open()

    expect(await screen.findByTestId('cluster-loading')).toBeInTheDocument()
    status.release()
    expect(await screen.findByTestId('replica-reeve-0', undefined, { timeout: 3000 })).toBeInTheDocument()
  })

  it('says the cluster could not be loaded, not that there are no replicas, and recovers on Retry', async () => {
    const user = setupUser()
    server.use(http.get('/api/system/status', () => HttpResponse.json({ title: 'Boom' }, { status: 500 })))

    await open()

    const alert = (await screen.findAllByText(/cluster state could not be loaded/i))[0].closest('[role="alert"]') as HTMLElement
    expect(screen.queryByText(/no replicas are known/i)).not.toBeInTheDocument()
    serveCluster([current])
    await user.click(within(alert).getByRole('button', { name: 'Retry' }))
    expect(await row('reeve-0')).toBeInTheDocument()
  })

  it('says the cluster state is unavailable when the server could not read it', async () => {
    server.use(http.get('/api/system/status', () => HttpResponse.json(statusResponse({
      boxes: [wireBox('cluster', 'Unavailable', 'Cluster state is unavailable')],
    }))))

    await open()

    expect(await screen.findAllByText('Cluster state is unavailable')).not.toHaveLength(0)
    expect(screen.queryByText(/no replicas are known/i)).not.toBeInTheDocument()
  })

  it('hides the Cluster tab from a viewer without home.manage and explains a direct visit', async () => {
    server.use(http.get('/api/system/status', () => HttpResponse.json(statusResponse({ boxes: [wireBox('plugins', 'Ok', '14 instances healthy')] }))))

    await open(['integrations.manage'])

    expect(await screen.findByTestId('cluster-denied')).toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: 'Cluster' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /restart/i })).not.toBeInTheDocument()
  })

  it('shows the Cluster tab to a viewer with home.manage', async () => {
    serveCluster([current])

    await open()

    expect(await screen.findByRole('tab', { name: 'Cluster' })).toHaveAttribute('aria-selected', 'true')
  })

  it('has no Recovery entry in the nav', async () => {
    serveCluster([current])

    await open()

    const nav = await screen.findByRole('navigation', { name: /primary navigation/i })
    await within(nav).findByRole('link', { name: /system status/i })
    expect(within(nav).queryByRole('link', { name: /recovery/i })).not.toBeInTheDocument()
  })
})

describe('Cluster tab · logs', () => {
  const lines = (text: string, replicaId = 'reeve-0') => ({
    replicaId, truncated: false,
    lines: [{ timestampUtc: '2026-05-22T10:00:00Z', level: 'Information', message: text, exception: null }],
  })
  const logsButton = async (id: string) => within(await row(id)).getByRole('button', { name: 'Logs' })

  it('reads nothing until the logs of a card are opened, and then only those of that replica', async () => {
    const user = setupUser()
    const asked: string[] = []
    serveCluster([current, sibling])
    server.use(http.get('/api/system/replicas/:id/logs', ({ params }) => {
      asked.push(String(params.id))
      return HttpResponse.json(lines('Booting', String(params.id)))
    }))

    await open()
    const button = await logsButton('reeve-1')
    expect(asked).toEqual([])
    await user.click(button)

    expect(await within(await row('reeve-1')).findByText(/Booting/)).toBeInTheDocument()
    expect(within(await row('reeve-0')).queryByText(/Booting/)).not.toBeInTheDocument()
    expect(asked).toEqual(['reeve-1'])
  })

  it('shows the notice instead of the log, and reads nothing, while diagnostic logs is off', async () => {
    const user = setupUser()
    let calls = 0
    serveCluster([current])
    server.use(http.get('/api/system/replicas/:id/logs', () => { calls += 1; return HttpResponse.json(lines('Booting')) }))

    await renderApp({
      path: '/app/system/cluster',
      user: buildUser(OPERATOR, ['Operator'], { matterBridge: true, managedFeatures: [], diagnosticLogs: false }),
    })
    await user.click(await logsButton('reeve-0'))

    expect(await within(await row('reeve-0')).findByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.queryByTestId('cluster-logs-lines')).not.toBeInTheDocument()
    expect(screen.queryByTestId('cluster-logs-error')).not.toBeInTheDocument()
    expect(calls).toBe(0)
  })

  it('reads again only when Refresh is pressed', async () => {
    const user = setupUser()
    let version = 'first'
    let calls = 0
    serveCluster([current])
    server.use(http.get('/api/system/replicas/:id/logs', () => { calls += 1; return HttpResponse.json(lines(version)) }))

    await open()
    await user.click(await logsButton('reeve-0'))
    expect(await screen.findByText(/first/)).toBeInTheDocument()
    version = 'second'
    await user.click(screen.getByRole('button', { name: 'Refresh' }))

    expect(await screen.findByText(/second/)).toBeInTheDocument()
    expect(calls).toBe(2)
  })

  it('reads again when the logs are closed and opened again', async () => {
    const user = setupUser()
    let calls = 0
    serveCluster([current])
    server.use(http.get('/api/system/replicas/:id/logs', () => { calls += 1; return HttpResponse.json(lines('hello')) }))

    await open()
    const toggle = await logsButton('reeve-0')
    await user.click(toggle)
    await screen.findByText(/hello/)
    await user.click(toggle)
    await waitFor(() => expect(screen.queryByText(/hello/)).not.toBeInTheDocument())
    await user.click(toggle)

    await screen.findByText(/hello/)
    await waitFor(() => expect(calls).toBe(2))
  })

  it.each([
    { status: 503, body: { title: 'x', errorCode: 'REPLICA_NO_ANSWER' }, message: 'It did not answer. It may already be restarting.' },
    { status: 500, body: { title: 'The log buffer is broken.' }, message: 'The log buffer is broken.' },
  ])('says the logs could not be read rather than that there are none ($status)', async ({ status, body, message }) => {
    const user = setupUser()
    serveCluster([current])
    server.use(http.get('/api/system/replicas/:id/logs', () => HttpResponse.json(body, { status })))

    await open()
    await user.click(await logsButton('reeve-0'))

    expect(await screen.findByTestId('cluster-logs-error')).toHaveTextContent(message)
    expect(screen.queryByText(/no log entries/i)).not.toBeInTheDocument()
  })

  it('says so when the buffer is empty', async () => {
    const user = setupUser()
    serveCluster([current])
    server.use(http.get('/api/system/replicas/:id/logs', () => HttpResponse.json({ replicaId: 'reeve-0', lines: [], truncated: false })))

    await open()
    await user.click(await logsButton('reeve-0'))

    expect(await screen.findByText(/no log entries captured/i)).toBeInTheDocument()
  })
})

describe('Cluster box on the Overview', () => {
  it('lists the replicas, says which did not answer and links to the Cluster tab', async () => {
    serveCluster([current, { ...sibling, answered: false }], 'Attention')

    await renderApp({ path: '/app/system', user: buildUser(OPERATOR, ['Operator']) })

    const cluster = await screen.findByTestId('box-cluster')
    const items = await within(cluster).findAllByRole('listitem')
    expect(items.map((item) => item.textContent)).toEqual(['reeve-0build 5.4.1', 'reeve-1build 5.4.1Did not answer'])
    expect(within(cluster).getByRole('link', { name: 'Open Cluster' })).toHaveAttribute('href', '/app/system/cluster')
  })
})

describe('Cluster tab · navigation', () => {
  it('highlights no tab on the Cluster address for a viewer who may not see that tab', async () => {
    server.use(http.get('/api/system/status', () => HttpResponse.json(statusResponse({ boxes: [wireBox('plugins', 'Ok', 'fine')] }))))

    await open(['integrations.manage'])

    expect(await screen.findByTestId('cluster-denied')).toBeInTheDocument()
    expect(screen.getByRole('tab', { name: 'Overview' })).toHaveAttribute('aria-selected', 'false')
  })
})
