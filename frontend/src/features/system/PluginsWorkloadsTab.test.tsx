import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { buildPluginInstance, buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { alertPage, statusResponse, wireAlert, wireBox } from '../../test/systemFixtures'
import { gatewayDetail, INSTANCE_A, WORKLOAD_A, wireVolume, wireWorkload, workloadsDetail } from '../../test/systemTabFixtures'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

const OPERATOR = ['integrations.manage', 'workloads.approve']

beforeAll(async () => {
  seedAdvancedHost()
  serveNoAlerts()
  serveStatus([
    wireBox('plugins', 'Ok', '14 instances healthy', { faults: [], waitingForSecrets: [] }),
    wireBox('workloads', 'Ok', '1 workloads · 1 volumes', workloadsDetail()),
    wireBox('gateway', 'Ok', '1 live sessions · 0 recent handshake failures', gatewayDetail()),
    wireBox('version', 'Ok', '5.4.1 on every replica'),
  ])
  await warmUpRoute(
    { path: '/app/system/plugins', user: buildUser(OPERATOR, ['Operator']) },
    async (wait) => within(await screen.findByTestId('box-plugins', {}, wait)).findByText(/14 instances healthy/, {}, wait),
  )
})

function seedAdvancedHost() {
  useViewModeStore.setState({ mode: 'advanced' })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () => HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } })),
    http.get('/api/plugins/instances', () => HttpResponse.json([buildPluginInstance({ id: INSTANCE_A, displayName: 'Matter hub' })])),
  )
}

beforeEach(seedAdvancedHost)

afterEach(() => {
  resetViewModeStore()
})

function serveNoAlerts() {
  server.use(http.get('/api/alerts', () => HttpResponse.json(alertPage([]))))
}

function serveStatus(boxes: unknown[]) {
  server.use(http.get('/api/system/status', () => HttpResponse.json(statusResponse({ boxes }))))
}

function open(permissions = OPERATOR) {
  return renderApp({ path: '/app/system/plugins', user: buildUser(permissions, ['Operator']) })
}

describe('Plugins & workloads tab', () => {
  it('lists the healthy boxes as one line each, with the volume capacity once expanded', async () => {
    serveNoAlerts()
    serveStatus([
      wireBox('plugins', 'Ok', '14 instances healthy', { faults: [], waitingForSecrets: [] }),
      wireBox('workloads', 'Ok', '1 workloads · 1 volumes', workloadsDetail()),
      wireBox('gateway', 'Ok', '1 live sessions · 0 recent handshake failures', gatewayDetail()),
      wireBox('version', 'Ok', '5.4.1 on every replica'),
    ])

    await open()

    expect(await within(await screen.findByTestId('box-plugins')).findByText(/14 instances healthy/)).toBeInTheDocument()
    expect(screen.getByTestId('box-version')).toHaveTextContent('5.4.1 on every replica')
    expect(screen.queryByText('/data')).not.toBeInTheDocument()

    await userEvent.click(within(screen.getByTestId('box-workloads')).getByRole('button'))
    expect(await screen.findByText('/data')).toBeInTheDocument()
    expect(screen.getByText(/10Gi/)).toBeInTheDocument()
  })

  it('opens boxes with a problem expanded and names the replica that reports a fault', async () => {
    serveNoAlerts()
    serveStatus([
      wireBox('workloads', 'Attention', '1 workloads need attention · 2 volumes awaiting a decision', workloadsDetail({
        workloads: [wireWorkload({ state: 'Degraded', needsAttention: true })],
        volumesAwaitingDecision: 2,
        volumes: [{ workloadInstanceId: WORKLOAD_A, providerAvailable: true, volumes: [wireVolume({ actualCapacity: '5Gi', requestedSize: '20Gi', resizeState: 'resizing', resizeMessage: 'Resizing to 20Gi' })], message: null }],
      })),
      wireBox('plugins', 'Attention', '13 instances healthy · 1 faulted', {
        faults: [{ replicaId: 'reeve-1', instanceId: INSTANCE_A, pluginTypeId: 'matter', message: 'Assembly failed to load' }], waitingForSecrets: [],
      }),
      wireBox('version', 'Ok', '5.4.1 on every replica'),
    ])

    await open()

    const fault = await screen.findByRole('list', { name: 'Faulted plugin instances' })
    expect(within(fault).getByText('on reeve-1')).toBeInTheDocument()
    expect(await within(fault).findByRole('link', { name: 'Matter hub' })).toHaveAttribute('href', `/app/admin/plugins/${INSTANCE_A}/diagnostics`)
    const workloads = await screen.findByRole('list', { name: 'Workloads' })
    const workloadLink = within(workloads).getByRole('link', { name: 'Matter hub' })
    expect(workloadLink).toHaveAttribute('href', `/app/admin/plugins/${INSTANCE_A}/deployment`)
    expect(workloadLink.getAttribute('href')).not.toContain(WORKLOAD_A)
    const awaiting = await screen.findByTestId('volumes-awaiting-decision')
    expect(awaiting).toHaveTextContent('2 detached volumes await a decision')
    expect(within(awaiting).getByRole('link', { name: 'Decide' })).toBeInTheDocument()
    expect(screen.getByText('Resizing to 20Gi')).toBeInTheDocument()
    expect(screen.getByText(/5Gi \(requested 20Gi\)/)).toBeInTheDocument()
    const order = screen.getAllByTestId(/^box-/).map((node) => node.getAttribute('data-testid'))
    expect(order.indexOf('box-version')).toBe(order.length - 1)
  })

  it('keeps the fault list in place when the box alerts arrive with nothing to show', async () => {
    let release!: () => void
    const alertsHeld = new Promise<void>((resolve) => { release = resolve })
    server.use(http.get('/api/alerts', async () => {
      await alertsHeld
      return HttpResponse.json(alertPage([]))
    }))
    serveStatus([
      wireBox('plugins', 'Attention', '13 instances healthy · 1 faulted', {
        faults: [{ replicaId: 'reeve-1', instanceId: INSTANCE_A, pluginTypeId: 'matter', message: 'Assembly failed to load' }], waitingForSecrets: [],
      }),
    ])

    await open()

    const fault = await screen.findByRole('list', { name: 'Faulted plugin instances' })
    expect(within(screen.getByTestId('box-plugins')).getByTestId('alerts-loading')).toBeInTheDocument()
    release()
    await waitFor(() => expect(screen.queryByTestId('alerts-loading')).not.toBeInTheDocument())
    expect(fault).toBeInTheDocument()
  })

  it('lists a plugin whose workload failed as unhealthy, with the reason and the way to its deployment tab', async () => {
    serveNoAlerts()
    serveStatus([
      wireBox('plugins', 'Attention', '0 instances healthy · 1 unhealthy', {
        faults: [], waitingForSecrets: [],
        unhealthy: [{ replicaId: null, instanceId: INSTANCE_A, healthStatus: 'Unhealthy', message: "Workload 'simulator' is Failed.", cause: 'Workload' }],
      }),
    ])

    await open()

    const unhealthy = await screen.findByRole('list', { name: 'Unhealthy plugin instances' })
    expect(within(unhealthy).getByText('Unhealthy')).toBeInTheDocument()
    expect(within(unhealthy).getByText("Workload 'simulator' is Failed.")).toBeInTheDocument()
    expect(await within(unhealthy).findByRole('link', { name: 'Matter hub' })).toHaveAttribute('href', `/app/admin/plugins/${INSTANCE_A}/deployment`)
  })

  const INSTANCE_B = '00000000-0000-4000-8000-0000000000b2'
  const INSTANCE_C = '00000000-0000-4000-8000-0000000000c3'

  it('shows the supervisor state of a pooled instance beside its health and nothing for an instance without one', async () => {
    serveNoAlerts()
    serveStatus([
      wireBox('plugins', 'Attention', '0 instances healthy · 2 unhealthy · 1 faulted', {
        faults: [{ replicaId: 'reeve-0', instanceId: INSTANCE_A, pluginTypeId: 'matter', message: 'The start failed.', supervisorState: 'BackingOff' }],
        waitingForSecrets: [],
        unhealthy: [
          { replicaId: null, instanceId: INSTANCE_B, healthStatus: 'Unhealthy', message: 'Its outcome is unknown.', cause: 'Plugin', supervisorState: 'Unknown' },
          { replicaId: 'reeve-0', instanceId: INSTANCE_C, healthStatus: 'Degraded', message: 'Connecting.', cause: 'Plugin' },
        ],
      }),
    ])

    await open()

    const faults = await screen.findByRole('list', { name: 'Faulted plugin instances' })
    expect(within(faults).getByTestId('supervisor-state')).toHaveTextContent('Backing off')
    const unhealthy = screen.getByRole('list', { name: 'Unhealthy plugin instances' })
    expect(within(unhealthy).getAllByTestId('supervisor-state').map((chip) => chip.textContent)).toEqual(['Outcome unknown'])
  })

  it('sends a plugin whose own report is degraded to its diagnostics', async () => {
    serveNoAlerts()
    serveStatus([
      wireBox('plugins', 'Attention', '0 instances healthy · 1 unhealthy', {
        faults: [], waitingForSecrets: [],
        unhealthy: [{ replicaId: 'reeve-0', instanceId: INSTANCE_A, healthStatus: 'Degraded', message: 'Connecting to MQTT broker.', cause: 'Plugin' }],
      }),
    ])

    await open()

    const unhealthy = await screen.findByRole('list', { name: 'Unhealthy plugin instances' })
    expect(await within(unhealthy).findByRole('link', { name: 'Matter hub' })).toHaveAttribute('href', `/app/admin/plugins/${INSTANCE_A}/diagnostics`)
  })

  it('sends a plugin whose pool is not running to the Pools tab', async () => {
    serveNoAlerts()
    serveStatus([
      wireBox('plugins', 'Attention', '0 instances healthy · 1 unhealthy', {
        faults: [], waitingForSecrets: [],
        unhealthy: [{ replicaId: null, instanceId: INSTANCE_A, healthStatus: 'Faulted', message: "The pool 'default' that runs this plugin is not running.", cause: 'Pool' }],
      }),
    ])

    await open()

    const unhealthy = await screen.findByRole('list', { name: 'Unhealthy plugin instances' })
    expect(within(unhealthy).getByText("The pool 'default' that runs this plugin is not running.")).toBeInTheDocument()
    expect(await within(unhealthy).findByRole('link', { name: 'Matter hub' })).toHaveAttribute('href', '/app/admin/plugin-pools')
  })

  it('sends a plugin whose pool is not connected to the Pools tab', async () => {
    const message = "The pool 'attic' that runs this plugin is not connected."
    serveNoAlerts()
    serveStatus([
      wireBox('plugins', 'Attention', '0 instances healthy · 1 unhealthy', {
        faults: [], waitingForSecrets: [],
        unhealthy: [{ replicaId: null, instanceId: INSTANCE_A, healthStatus: 'Faulted', message, cause: 'Pool' }],
      }),
    ])

    await open()

    const unhealthy = await screen.findByRole('list', { name: 'Unhealthy plugin instances' })
    expect(within(unhealthy).getByText(message)).toBeInTheDocument()
    expect(await within(unhealthy).findByRole('link', { name: 'Matter hub' })).toHaveAttribute('href', '/app/admin/plugin-pools')
  })

  it('names why a workload needs attention and marks a volume whose claim is gone', async () => {
    serveNoAlerts()
    serveStatus([
      wireBox('workloads', 'Attention', '1 workload needs attention · 1 volume', workloadsDetail({
        workloads: [wireWorkload({ state: 'Degraded', needsAttention: true, stateMessage: 'Deploy stalled for over 10 min: 0/1 ready.' })],
        volumes: [{ workloadInstanceId: WORKLOAD_A, providerAvailable: true, volumes: [wireVolume({ actualCapacity: null, resizeState: 'missing', resizeMessage: "The volume's persistent volume claim does not exist." })], message: null }],
      })),
      wireBox('version', 'Ok', '5.4.1 on every replica'),
    ])

    await open()

    const workloads = await screen.findByRole('list', { name: 'Workloads' })
    expect(within(workloads).getByTestId('workload-state-message')).toHaveTextContent('Deploy stalled for over 10 min: 0/1 ready.')
    expect(within(workloads).getByText('Claim missing')).toBeInTheDocument()
    expect(within(workloads).queryByText(/persistent volume claim does not exist/)).not.toBeInTheDocument()
  })

  it('marks a workload that failed its handshake and has no live session', async () => {
    serveNoAlerts()
    serveStatus([
      wireBox('gateway', 'Attention', '0 live sessions · 1 recent handshake failures', gatewayDetail({
        totalInstancesWithDiagnostics: 1,
        recentHandshakeFailures: [{ instanceId: WORKLOAD_A, lastAttemptState: 'Rejected', lastAttemptDetail: 'spec hash mismatch', lastAttemptAtUtc: '2026-05-22T10:00:00Z', lastDisconnectCause: 'None', lastDisconnectAtUtc: null }],
      })),
    ])

    await open()

    const failures = await screen.findByRole('list', { name: 'Recent handshake failures' })
    expect(within(failures).getByText('No live session')).toBeInTheDocument()
    expect(within(failures).getByText('Matter hub')).toBeInTheDocument()
    expect(screen.getByTestId('gateway-connected')).toHaveTextContent('0 of 1 workloads with diagnostics have a live session')
    expect(within(failures).getByText(/spec hash mismatch/)).toBeInTheDocument()
  })

  it('counts the connected workloads from the diagnostics, not from the live sessions', async () => {
    serveNoAlerts()
    serveStatus([
      wireBox('gateway', 'Attention', '3 live sessions · 0 recent handshake failures', gatewayDetail({
        liveSessionCount: 3, lastSeenConnectedFromDiagnostics: 1, totalInstancesWithDiagnostics: 2,
      })),
    ])

    await open()

    expect(await screen.findByTestId('gateway-connected')).toHaveTextContent('1 of 2 workloads with diagnostics have a live session')
  })

  it('tells apart the gateway rows of two workloads of one plugin', async () => {
    const other = '77777777-7777-4777-8777-777777777777'
    serveNoAlerts()
    serveStatus([
      wireBox('gateway', 'Attention', '0 live sessions · 2 recent handshake failures', gatewayDetail({
        totalInstancesWithDiagnostics: 2,
        workloads: [
          { workloadInstanceId: WORKLOAD_A, pluginInstanceId: INSTANCE_A, workloadId: 'bridge', displayName: 'Matter hub' },
          { workloadInstanceId: other, pluginInstanceId: INSTANCE_A, workloadId: 'thread', displayName: 'Matter hub' },
        ],
        recentHandshakeFailures: [WORKLOAD_A, other].map((id) => ({ instanceId: id, lastAttemptState: 'Rejected', lastAttemptDetail: null, lastAttemptAtUtc: null, lastDisconnectCause: 'None', lastDisconnectAtUtc: null })),
      })),
    ])

    await open()

    const failures = await screen.findByRole('list', { name: 'Recent handshake failures' })
    expect(within(failures).getByText('Matter hub (bridge)')).toBeInTheDocument()
    expect(within(failures).getByText('Matter hub (thread)')).toBeInTheDocument()
  })

  it('counts the alerts that need attention in the tab label', async () => {
    server.use(http.get('/api/alerts', ({ request }) => {
      const params = new URL(request.url).searchParams
      return HttpResponse.json(params.get('box') === 'PluginsAndWorkloads' ? alertPage([wireAlert({ severity: 'Error' })], 2) : alertPage([]))
    }))
    serveStatus([wireBox('version', 'Ok', '5.4.1 on every replica')])

    await open()

    expect(await screen.findByLabelText('2 need attention')).toBeInTheDocument()
    expect(within(screen.getByRole('tab', { name: /Plugins & workloads/ })).getByLabelText('2 need attention')).toBeInTheDocument()
  })

  it('shows an error with Retry when the status cannot be read, never the empty state', async () => {
    serveNoAlerts()
    server.use(http.get('/api/system/status', () => HttpResponse.json({ title: 'Down' }, { status: 500 })))

    await open()

    expect(await screen.findByText(/System status could not be loaded/)).toBeInTheDocument()
    expect(screen.getAllByText(/could not be loaded/)).toHaveLength(1)
    expect(screen.getAllByRole('button', { name: 'Retry' })).toHaveLength(1)
    expect(screen.queryByText(/No status areas are available/)).not.toBeInTheDocument()
  })

  it('sends a viewer without a permission of this tab back to the overview', async () => {
    serveNoAlerts()
    serveStatus([])

    await renderApp({ path: '/app/system/plugins', user: buildUser(['home.manage'], ['Operator']) })

    expect(await screen.findByText(/No status areas are available/)).toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: 'Plugins & workloads' })).not.toBeInTheDocument()
  })
})
