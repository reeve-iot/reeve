import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { alertPage, statusResponse, wireAlert, wireBox, wireReplica } from '../../test/systemFixtures'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

const OPERATOR = ['integrations.manage', 'home.manage']

beforeAll(async () => {
  seedAdvancedHost()
  serveCluster([healthy], 'Attention')
  server.use(http.get('/api/alerts', ({ request }) => HttpResponse.json(alertPage(new URL(request.url).searchParams.get('box') === 'Cluster'
    ? [wireAlert({ kind: 'cluster.start_refused', box: 'Cluster', severity: 'Warning', lifecycle: 'Event', message: 'Replica reeve-1 refused to start.' })]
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

const healthy = wireReplica({ replicaId: 'reeve-0' })
const safeMode = wireReplica({ replicaId: 'reeve-1', safeMode: true, safeModeReason: 'plugin load failed twice' })
const stopped = wireReplica({ replicaId: 'reeve-2', bootState: 'Stopped', reportedAtUtc: null, expectedToReport: false, buildVersion: '5.3.0' })
const silent = wireReplica({ replicaId: 'reeve-3', bootState: 'Stopped', reportedAtUtc: null, lastSeenLiveUtc: '2026-05-22T09:30:00Z' })
const runningSilent = wireReplica({ replicaId: 'reeve-4', reportedAtUtc: null, lastSeenLiveUtc: '2026-05-22T09:30:00Z' })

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
  it('shows an alert no replica row carries, above the replicas that are still listed', async () => {
    serveCluster([healthy], 'Attention')
    server.use(http.get('/api/alerts', ({ request }) => HttpResponse.json(alertPage(new URL(request.url).searchParams.get('box') === 'Cluster'
      ? [wireAlert({ kind: 'cluster.start_refused', box: 'Cluster', severity: 'Warning', lifecycle: 'Event', message: 'Replica reeve-1 refused to start.' })]
      : []))))

    await open()

    const alerts = await screen.findByRole('region', { name: 'Alerts' })
    expect(within(alerts).getByText(/refused to start/)).toBeInTheDocument()
    expect(within(alerts).getByRole('link', { name: 'Alerts' })).toHaveAttribute('href', '/app/system/alerts?box=Cluster')
    expect(await row('reeve-0')).toBeInTheDocument()
  })

  it('shows no alerts section when the cluster has no open alert', async () => {
    serveCluster([healthy])

    await open()

    await row('reeve-0')
    expect(screen.queryByRole('region', { name: 'Alerts' })).not.toBeInTheDocument()
  })

  it('says the alerts could not be read, and still lists the replicas', async () => {
    serveCluster([healthy], 'Attention')
    server.use(http.get('/api/alerts', () => HttpResponse.json({ title: 'Down' }, { status: 500 })))

    await open()

    expect(await screen.findByText(/The alerts could not be loaded/)).toBeInTheDocument()
    expect(await row('reeve-0')).toBeInTheDocument()
  })
})

describe('Cluster tab · replicas', () => {
  it('lists every replica with its state, build and safe-mode reason', async () => {
    serveCluster([healthy, safeMode, stopped, silent, runningSilent], 'Attention')

    await open()

    const ok = await row('reeve-0')
    expect(ok).toHaveTextContent('Running')
    expect(ok).toHaveTextContent('build 5.4.1')
    expect(await row('reeve-1')).toHaveTextContent('Safe mode')
    expect(await row('reeve-1')).toHaveTextContent('plugin load failed twice')
    expect(await row('reeve-3')).toHaveTextContent(/no status report since May 2[12]/)
    expect(await row('reeve-4')).toHaveTextContent('no status report')
    expect(await row('reeve-4')).not.toHaveTextContent('no status report since')
    expect(await row('reeve-2')).toHaveTextContent('Stopped')
    expect(await row('reeve-2')).not.toHaveTextContent('no status report')
  })

  it('lists the unit kinds each replica holds, and a kind that shows on two replicas at once', async () => {
    serveCluster([
      wireReplica({ replicaId: 'reeve-0', heldUnitKinds: ['trigger-host', 'oauth-token-refresh'] }),
      wireReplica({ replicaId: 'reeve-1', heldUnitKinds: ['trigger-host'] }),
      wireReplica({ replicaId: 'reeve-2', heldUnitKinds: [] }),
      wireReplica({ replicaId: 'reeve-3' }),
    ])

    await open()

    expect(await row('reeve-0')).toHaveTextContent('Runs trigger-host, oauth-token-refresh')
    expect(await row('reeve-1')).toHaveTextContent('Runs trigger-host')
    expect(within(await row('reeve-2')).queryByTestId('units-reeve-2')).not.toBeInTheDocument()
    expect(within(await row('reeve-3')).queryByTestId('units-reeve-3')).not.toBeInTheDocument()
  })

  it('offers Restart on a running replica and Remove from list on one that is not running', async () => {
    serveCluster([healthy, stopped])

    await open()

    expect(within(await row('reeve-0')).getByRole('button', { name: 'Restart' })).toBeInTheDocument()
    expect(within(await row('reeve-0')).queryByRole('button', { name: /remove/i })).not.toBeInTheDocument()
    expect(within(await row('reeve-2')).getByRole('button', { name: 'Remove from list' })).toBeInTheDocument()
    expect(within(await row('reeve-2')).queryByRole('button', { name: /restart/i })).not.toBeInTheDocument()
  })

  it('keeps the replicas visible and disables Restart with the notice while host operations is off', async () => {
    serveCluster([healthy, stopped])

    await renderApp({
      path: '/app/system/cluster',
      user: buildUser(OPERATOR, ['Operator'], { matterBridge: true, managedFeatures: [], hostOperations: false }),
    })

    expect(await screen.findByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(within(await row('reeve-0')).getByRole('button', { name: 'Restart' })).toBeDisabled()
    expect(within(await row('reeve-2')).getByRole('button', { name: 'Remove from list' })).toBeEnabled()
  })

  it('restarts the replica of the row after a confirmation, and says which replica answered', async () => {
    const user = setupUser()
    let body: unknown = null
    serveCluster([healthy, safeMode], 'Attention')
    server.use(http.post('/api/admin/recovery/restart', async ({ request }) => {
      body = await request.json()
      return HttpResponse.json({ targetReplicaId: 'reeve-1', isCurrentReplica: false }, { status: 202 })
    }))

    await open()
    await user.click(within(await row('reeve-1')).getByRole('button', { name: 'Exit safe mode and restart' }))
    expect(body).toBeNull()
    expect(screen.getByTestId('cluster-confirm-text')).toHaveTextContent('reeve-1')
    await user.click(screen.getByTestId('cluster-confirm-button'))

    expect(await screen.findByTestId('restart-acknowledged')).toHaveTextContent('reeve-1')
    expect(body).toEqual({ confirm: true, replicaId: 'reeve-1' })
  })

  it('restarts nothing when the confirmation is cancelled', async () => {
    const user = setupUser()
    let called = false
    serveCluster([healthy])
    server.use(http.post('/api/admin/recovery/restart', () => { called = true; return HttpResponse.json({}, { status: 202 }) }))

    await open()
    await user.click(within(await row('reeve-0')).getByRole('button', { name: 'Restart' }))
    await user.click(await screen.findByRole('button', { name: 'Cancel' }))

    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    expect(called).toBe(false)
    expect(screen.queryByTestId('restart-acknowledged')).not.toBeInTheDocument()
  })

  it('shows the refusal when a restart fails', async () => {
    const user = setupUser()
    serveCluster([healthy])
    server.use(http.post('/api/admin/recovery/restart', () => HttpResponse.json({ title: 'Replica took the request and did not answer.' }, { status: 504 })))

    await open()
    await user.click(within(await row('reeve-0')).getByRole('button', { name: 'Restart' }))
    await user.click(screen.getByTestId('cluster-confirm-button'))

    expect(await screen.findByTestId('cluster-action-error')).toHaveTextContent('did not answer')
    expect(screen.queryByTestId('restart-acknowledged')).not.toBeInTheDocument()
  })

  it('removes a stopped replica from the list after a confirmation and reloads the list', async () => {
    const user = setupUser()
    let removed: string | null = null
    let replicas = [healthy, stopped]
    server.use(
      http.get('/api/system/status', () => HttpResponse.json(statusResponse({ boxes: [wireBox('cluster', 'Ok', `${replicas.length} replicas`, { replicas })] }))),
      http.delete('/api/system/replicas/:id', ({ params }) => {
        removed = String(params.id)
        replicas = [healthy]
        return new HttpResponse(null, { status: 204 })
      }),
    )

    await open()
    await user.click(within(await row('reeve-2')).getByRole('button', { name: 'Remove from list' }))
    expect(removed).toBeNull()
    await user.click(screen.getByTestId('cluster-confirm-button'))

    await waitFor(() => expect(screen.queryByTestId('replica-reeve-2')).not.toBeInTheDocument())
    expect(removed).toBe('reeve-2')
    expect(screen.getByTestId('replica-reeve-0')).toBeInTheDocument()
  })

  it('keeps the replica and says why when the server refuses the removal', async () => {
    const user = setupUser()
    serveCluster([healthy, stopped])
    server.use(http.delete('/api/system/replicas/:id', () => HttpResponse.json({ title: 'A replica that is live in cluster membership cannot be removed.' }, { status: 409 })))

    await open()
    await user.click(within(await row('reeve-2')).getByRole('button', { name: 'Remove from list' }))
    await user.click(screen.getByTestId('cluster-confirm-button'))

    expect(await screen.findByTestId('cluster-action-error')).toHaveTextContent('live in cluster membership')
    expect(screen.getByTestId('replica-reeve-2')).toBeInTheDocument()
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
      return HttpResponse.json(statusResponse({ boxes: [wireBox('cluster', 'Ok', '1 replicas', { replicas: [healthy] })] }))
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
    serveCluster([healthy])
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
    expect(screen.queryByRole('button', { name: /restart|remove/i })).not.toBeInTheDocument()
  })

  it('shows the Cluster tab to a viewer with home.manage', async () => {
    serveCluster([healthy])

    await open()

    expect(await screen.findByRole('tab', { name: 'Cluster' })).toHaveAttribute('aria-selected', 'true')
  })

  it('has no Recovery entry in the nav', async () => {
    serveCluster([healthy])

    await open()

    const nav = await screen.findByRole('navigation', { name: /primary navigation/i })
    await within(nav).findByRole('link', { name: /system status/i })
    expect(within(nav).queryByRole('link', { name: /recovery/i })).not.toBeInTheDocument()
  })
})

describe('Cluster tab · logs', () => {
  const lines = (text: string) => ({
    replicaId: 'reeve-1', truncated: false,
    lines: [{ timestampUtc: '2026-05-22T10:00:00Z', level: 'Information', message: text, exception: null }],
  })

  it('reads nothing until the box is opened, then shows the replica in safe mode first', async () => {
    const user = setupUser()
    const asked: string[] = []
    serveCluster([healthy, safeMode], 'Attention')
    server.use(http.get('/api/system/replicas/:id/logs', ({ params }) => { asked.push(String(params.id)); return HttpResponse.json(lines('Booting')) }))

    await open()
    await row('reeve-1')
    expect(asked).toEqual([])
    await user.click(screen.getByRole('button', { name: 'Logs' }))

    expect(await screen.findByText(/Booting/)).toBeInTheDocument()
    expect(asked).toEqual(['reeve-1'])
    expect(screen.getByText(/from replica reeve-1/)).toBeInTheDocument()
  })

  it('shows the notice instead of the log, and reads nothing, while diagnostic logs is off', async () => {
    const user = setupUser()
    let calls = 0
    serveCluster([healthy, safeMode], 'Attention')
    server.use(http.get('/api/system/replicas/:id/logs', () => { calls += 1; return HttpResponse.json(lines('Booting')) }))

    await renderApp({
      path: '/app/system/cluster',
      user: buildUser(OPERATOR, ['Operator'], { matterBridge: true, managedFeatures: [], diagnosticLogs: false }),
    })
    await row('reeve-1')
    await user.click(screen.getByRole('button', { name: 'Logs' }))

    expect(await within(screen.getByTestId('cluster-logs')).findByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.queryByTestId('cluster-logs-lines')).not.toBeInTheDocument()
    expect(screen.queryByTestId('cluster-logs-error')).not.toBeInTheDocument()
    expect(calls).toBe(0)
  })

  it('reads again only when Refresh is pressed', async () => {
    const user = setupUser()
    let version = 'first'
    let calls = 0
    serveCluster([safeMode], 'Attention')
    server.use(http.get('/api/system/replicas/:id/logs', () => { calls += 1; return HttpResponse.json(lines(version)) }))

    await open()
    await user.click(await screen.findByRole('button', { name: 'Logs' }))
    expect(await screen.findByText(/first/)).toBeInTheDocument()
    version = 'second'
    await user.click(screen.getByRole('button', { name: 'Refresh' }))

    expect(await screen.findByText(/second/)).toBeInTheDocument()
    expect(calls).toBe(2)
  })

  it('reads again when the box is closed and opened again', async () => {
    const user = setupUser()
    let calls = 0
    serveCluster([healthy])
    server.use(http.get('/api/system/replicas/:id/logs', () => { calls += 1; return HttpResponse.json({ ...lines('hello'), replicaId: 'reeve-0' }) }))

    await open()
    const toggle = await screen.findByRole('button', { name: 'Logs' })
    await user.click(toggle)
    await screen.findByText(/hello/)
    await user.click(toggle)
    await waitFor(() => expect(screen.queryByText(/hello/)).not.toBeInTheDocument())
    await user.click(toggle)

    await screen.findByText(/hello/)
    expect(calls).toBe(2)
  })

  it('reads the replica the operator picks', async () => {
    const user = setupUser()
    const asked: string[] = []
    serveCluster([healthy, wireReplica({ replicaId: 'reeve-3' })])
    server.use(http.get('/api/system/replicas/:id/logs', ({ params }) => {
      asked.push(String(params.id))
      return HttpResponse.json({ ...lines('hello'), replicaId: String(params.id) })
    }))

    await open()
    await user.click(await screen.findByRole('button', { name: 'Logs' }))
    await screen.findByText(/from replica reeve-0/)
    await user.click(screen.getByRole('combobox', { name: 'Replica' }))
    await user.click(await screen.findByRole('option', { name: 'reeve-3' }))

    expect(await screen.findByText(/from replica reeve-3/)).toBeInTheDocument()
    expect(asked).toEqual(['reeve-0', 'reeve-3'])
  })

  it('says the logs could not be read rather than that there are none', async () => {
    const user = setupUser()
    serveCluster([healthy])
    server.use(http.get('/api/system/replicas/:id/logs', () => HttpResponse.json({ title: 'Replica log relay is unavailable.' }, { status: 503 })))

    await open()
    await user.click(await screen.findByRole('button', { name: 'Logs' }))

    expect(await screen.findByTestId('cluster-logs-error')).toHaveTextContent('relay is unavailable')
    expect(screen.queryByText(/no log entries/i)).not.toBeInTheDocument()
  })

  it('says so when the buffer is empty', async () => {
    const user = setupUser()
    serveCluster([healthy])
    server.use(http.get('/api/system/replicas/:id/logs', () => HttpResponse.json({ replicaId: 'reeve-0', lines: [], truncated: false })))

    await open()
    await user.click(await screen.findByRole('button', { name: 'Logs' }))

    expect(await screen.findByText(/no log entries captured/i)).toBeInTheDocument()
  })

  it('has no replica to read when none is running', async () => {
    const user = setupUser()
    serveCluster([stopped])

    await open()
    await user.click(await screen.findByRole('button', { name: 'Logs' }))

    expect(await screen.findByText(/no replica is running/i)).toBeInTheDocument()
  })
})

describe('Cluster tab · safe-mode plugin toggles', () => {
  const plugins = [
    { id: '11111111-1111-4111-8111-111111111111', pluginTypeId: 'reeve.mqtt', displayName: 'Garage MQTT', isEnabled: true },
    { id: '22222222-2222-4222-8222-222222222222', pluginTypeId: 'reeve.hue', displayName: 'Hue bridge', isEnabled: false },
  ]

  it('is absent while no replica is in safe mode', async () => {
    let asked = false
    serveCluster([healthy])
    server.use(http.get('/api/admin/recovery/plugins', () => { asked = true; return HttpResponse.json(plugins) }))

    await open()
    await row('reeve-0')

    expect(screen.queryByRole('heading', { name: 'Plugin instances' })).not.toBeInTheDocument()
    expect(asked).toBe(false)
  })

  it('lists the instances while a replica is in safe mode and flips the one toggled', async () => {
    const user = setupUser()
    let toggled: string | null = null
    serveCluster([healthy, safeMode], 'Attention')
    server.use(
      http.get('/api/admin/recovery/plugins', () => HttpResponse.json(plugins)),
      http.post('/api/admin/recovery/plugins/:id/toggle', ({ params }) => {
        toggled = String(params.id)
        plugins[0] = { ...plugins[0], isEnabled: false }
        return HttpResponse.json({ id: params.id, isEnabled: false })
      }),
    )

    await open()
    const toggle = await screen.findByLabelText('Toggle Garage MQTT')
    expect(toggle).toBeChecked()
    expect(screen.getByLabelText('Toggle Hue bridge')).not.toBeChecked()
    await user.click(toggle)

    await waitFor(() => expect(screen.getByLabelText('Toggle Garage MQTT')).not.toBeChecked())
    expect(toggled).toBe(plugins[0].id)
  })

  it('says the instances could not be loaded rather than that none exist', async () => {
    serveCluster([safeMode], 'Attention')
    server.use(http.get('/api/admin/recovery/plugins', () => HttpResponse.json({ title: 'Boom' }, { status: 500 })))

    await open()

    expect(await screen.findByText(/plugin instances could not be loaded/i)).toBeInTheDocument()
    expect(screen.queryByText(/no plugin instances/i)).not.toBeInTheDocument()
  })

  it('says so when no instance is configured', async () => {
    serveCluster([safeMode], 'Attention')
    server.use(http.get('/api/admin/recovery/plugins', () => HttpResponse.json([])))

    await open()

    expect(await screen.findByText(/no plugin instances are configured/i)).toBeInTheDocument()
  })
})

describe('Cluster tab · failure facts', () => {
  const failedAt = new Date(Date.now() - 2 * 3600_000).toISOString()

  it('names the last boot failure of a replica in safe mode whose failure count was reset', async () => {
    serveCluster([wireReplica({
      replicaId: 'reeve-1', safeMode: true, consecutiveFailures: 0, safeModeReason: 'Auto-engaged after 2 consecutive boot failures',
      lastFailureUtc: failedAt, lastFailureReason: 'Plugin reeve.hue threw on load',
    })], 'Attention')

    await open()

    const failure = await screen.findByTestId('failure-reeve-1')
    expect(failure).toHaveTextContent('Plugin reeve.hue threw on load')
    expect(failure).toHaveTextContent(/last boot failure [A-Z][a-z]{2} \d{1,2}, \d{2}:\d{2}/i)
    expect(await row('reeve-1')).toHaveTextContent('Auto-engaged after 2 consecutive boot failures')
  })

  it('counts the failed boots of a replica that is failing', async () => {
    serveCluster([wireReplica({
      replicaId: 'reeve-2', bootState: 'Failed', consecutiveFailures: 3, lastFailureUtc: failedAt, lastFailureReason: 'Database unreachable',
    })], 'Attention')

    await open()

    expect(await screen.findByTestId('failure-reeve-2')).toHaveTextContent(/3 failed boots, last failure [A-Z][a-z]{2} \d{1,2}, \d{2}:\d{2}: Database unreachable/)
  })

  it('does not show an old failure on a healthy running replica as a problem', async () => {
    serveCluster([wireReplica({ replicaId: 'reeve-0', consecutiveFailures: 0, lastFailureUtc: '2026-01-01T00:00:00Z', lastFailureReason: 'Database unreachable' })])

    await open()

    expect(await row('reeve-0')).toBeInTheDocument()
    expect(screen.queryByTestId('failure-reeve-0')).not.toBeInTheDocument()
    expect(screen.queryByText(/Database unreachable/)).not.toBeInTheDocument()
  })

  it.each(['Starting', 'Stopped'])('does not show an old failure on a %s replica', async (bootState) => {
    serveCluster([wireReplica({ replicaId: 'reeve-0', bootState, consecutiveFailures: 0, lastFailureUtc: '2026-01-01T00:00:00Z', lastFailureReason: 'Database unreachable' })])

    await open()

    expect(await row('reeve-0')).toBeInTheDocument()
    expect(screen.queryByTestId('failure-reeve-0')).not.toBeInTheDocument()
    expect(screen.queryByText(/Database unreachable/)).not.toBeInTheDocument()
  })

  it('applies the same rule to the replica rows of the Overview', async () => {
    serveCluster([
      wireReplica({ replicaId: 'reeve-0', lastFailureUtc: '2026-01-01T00:00:00Z', lastFailureReason: 'Old failure' }),
      wireReplica({ replicaId: 'reeve-1', safeMode: true, lastFailureUtc: failedAt, lastFailureReason: 'Plugin reeve.hue threw on load' }),
    ], 'Attention')

    await renderApp({ path: '/app/system', user: buildUser(OPERATOR, ['Operator']) })

    const cluster = await screen.findByTestId('box-cluster')
    expect(await within(cluster).findByText(/Plugin reeve.hue threw on load/)).toBeInTheDocument()
    expect(within(cluster).queryByText(/Old failure/)).not.toBeInTheDocument()
    expect(within(cluster).getByRole('link', { name: 'Manage replicas' })).toHaveAttribute('href', '/app/system/cluster')
  })

  it('warns before removing a failing replica that its count of failed boots resets', async () => {
    const user = setupUser()
    serveCluster([healthy, wireReplica({ replicaId: 'reeve-2', bootState: 'Failed', consecutiveFailures: 3, lastFailureUtc: failedAt, lastFailureReason: 'x' })], 'Attention')

    await open()
    await user.click(within(await row('reeve-2')).getByRole('button', { name: 'Remove from list' }))

    expect(screen.getByTestId('cluster-confirm-text')).toHaveTextContent(/count of failed boots, which resets to zero/)
  })
})

describe('Cluster tab · a replica the start-up window refused', () => {
  const refusedAt = new Date(Date.now() - 2 * 60_000).toISOString()
  const refused = wireReplica({
    replicaId: 'reeve-1', bootState: 'Refused', reportedAtUtc: null, consecutiveFailures: 2, lastFailureUtc: refusedAt,
    lastFailureReason: '[window] Replica reeve-0 runs 7.0.0 (active)', refusalReason: 'Replica reeve-0 runs 7.0.0 (active)',
  })

  it('names the refusal and its reason instead of a failed-boot count', async () => {
    serveCluster([healthy, refused], 'Attention')

    await open()

    const line = await screen.findByTestId('refusal-reeve-1')
    expect(line).toHaveTextContent(/Refused to start [A-Z][a-z]{2} \d{1,2}, \d{2}:\d{2}: Replica reeve-0 runs 7\.0\.0 \(active\)/)
    expect(line).not.toHaveTextContent('[window]')
    expect(screen.queryByTestId('failure-reeve-1')).not.toBeInTheDocument()
    expect(within(await row('reeve-1')).getByRole('button', { name: 'Remove from list' })).toBeInTheDocument()
  })

  it('marks the refusal alert on the replica row rather than listing it again', async () => {
    serveCluster([healthy, refused], 'Attention')
    server.use(http.get('/api/alerts', ({ request }) => HttpResponse.json(alertPage(new URL(request.url).searchParams.get('box') === 'Cluster'
      ? [wireAlert({ kind: 'cluster.start_refused', box: 'Cluster', severity: 'Warning', parameters: { replica: 'reeve-1' }, message: 'Replica reeve-1 was refused at start-up: x.' })]
      : []))))

    await open()

    await screen.findByTestId('refusal-reeve-1')
    expect(screen.queryByRole('region', { name: 'Alerts' })).not.toBeInTheDocument()
  })

  it('shows the refusal on the Overview too', async () => {
    serveCluster([healthy, refused], 'Attention')

    await renderApp({ path: '/app/system', user: buildUser(OPERATOR, ['Operator']) })

    const cluster = await screen.findByTestId('box-cluster')
    expect(await within(cluster).findByText(/Refused to start .*Replica reeve-0 runs 7\.0\.0/)).toBeInTheDocument()
  })
})

describe('Cluster tab · agrees with the safe-mode banner', () => {
  it('shows the plugin switches and a next-boot chip for a replica the banner counts as in safe mode', async () => {
    serveCluster([healthy], 'Ok')
    server.use(
      http.get('/api/admin/recovery/status', () => HttpResponse.json({
        safeMode: false, reason: null, consecutiveFailures: 2, lastSuccessfulBootUtc: null, lastFailureUtc: null, lastFailureReason: null,
        replicaId: 'reeve-0', autoEngageThreshold: 2,
        replicas: [{ replicaId: 'reeve-0', isCurrent: true, consecutiveFailures: 2, atAutoEngageThreshold: true, lastSuccessfulBootUtc: null, lastFailureUtc: null, lastFailureReason: null, safeMode: false }],
      })),
      http.get('/api/admin/recovery/plugins', () => HttpResponse.json([{ id: '33333333-3333-4333-8333-333333333333', pluginTypeId: 'reeve.x', displayName: 'Plugin X', isEnabled: true }])),
    )

    await open()

    expect(await screen.findByLabelText('Toggle Plugin X')).toBeInTheDocument()
    expect(await row('reeve-0')).toHaveTextContent('Safe mode on next boot')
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
