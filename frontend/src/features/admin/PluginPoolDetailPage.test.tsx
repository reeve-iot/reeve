import { screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { buildUser } from '../../test/fixtures'
import type { PluginPoolDetailsResponse } from '../../contracts/generated/plugins'

const PATH = '/app/admin/plugin-pools/garage'
const lampId = '11111111-1111-4111-8111-111111111111'
const bellId = '22222222-2222-4222-8222-222222222222'

const healthy: PluginPoolDetailsResponse = {
  pool: {
    id: 'garage',
    name: 'Garage pool',
    connected: true,
    since: '2026-05-21T08:00:00Z',
    build: '1.0.0',
    isDefault: true,
    requiredProcesses: 1,
    replicas: 2,
    activeReplicas: 2,
    applicationId: null,
    types: [
      {
        pluginTypeId: 'zigbee',
        displayName: 'Zigbee',
        instances: [
          { instanceId: lampId, name: 'Lamp bridge', enabled: true, runningPoolId: 'garage' },
          { instanceId: bellId, name: 'Bell bridge', enabled: true, runningPoolId: 'garage' },
        ],
      },
      { pluginTypeId: 'spare', displayName: 'Spare', instances: [] },
    ],
  },
  replicas: [
    { key: 'one', hostName: 'pool-a', state: 'Active', build: '1.0.0', startedAt: '2026-05-21T08:00:00Z', lastSeenAt: '2026-05-21T09:00:00Z' },
    { key: 'two', hostName: 'pool-b', state: 'Active', build: '1.0.0', startedAt: '2026-05-21T08:00:00Z', lastSeenAt: '2026-05-21T09:00:00Z' },
  ],
  instances: [
    { instanceId: lampId, name: 'Lamp bridge', pluginTypeId: 'zigbee', enabled: true, state: 'Running', healthStatus: 'Healthy', healthMessage: null, faultCode: null, faultMessage: null, replicaKey: 'one' },
    { instanceId: bellId, name: 'Bell bridge', pluginTypeId: 'zigbee', enabled: true, state: 'Failed', healthStatus: null, healthMessage: null, faultCode: 'start_failed', faultMessage: 'No port', replicaKey: 'one' },
  ],
  statesReadable: true,
  placementReadable: true,
}

function serve(details: PluginPoolDetailsResponse) {
  server.use(http.get('/api/plugins/pools/garage/details', () => HttpResponse.json(details)))
}

const render = () => renderApp({ path: PATH, user: buildUser(['integrations.manage', 'workloads.approve']) })

describe('PluginPoolDetailPage', () => {
  beforeAll(async () => {
    serve(healthy)
    await warmUpRoute({ path: PATH }, (wait) => screen.findByTestId('replica-one', {}, wait))
  }, 300_000)

  beforeEach(() => {
    server.use(
      http.get('/api/applications/types', () => HttpResponse.json([])),
      http.get('/api/applications', () => HttpResponse.json([])),
    )
  })

  it('shows each replica with what runs on it, the figures and the pool\'s alerts', async () => {
    serve(healthy)
    server.use(http.get('/api/alerts', () => HttpResponse.json({
      items: [alert('garage', 'Pool garage runs 2 of 3 replicas.'), alert('attic', 'Pool attic is away.')],
      total: 2, attentionCount: 0, criticalCount: 0,
    })))

    await render()

    const first = await screen.findByTestId('replica-one')
    expect(within(first).getByText('Lamp bridge')).toBeInTheDocument()
    expect(within(first).getByText('No port (start_failed)')).toBeInTheDocument()
    expect(within(screen.getByTestId('replica-two')).getByText('No plugin runs on this replica.')).toBeInTheDocument()
    expect(within(screen.getByTestId('figure-replicas')).getByText('2 of 2')).toBeInTheDocument()
    expect(within(screen.getByTestId('figure-instances')).getByText('1 running, 1 failed')).toBeInTheDocument()
    expect(within(screen.getByTestId('figure-version')).getByText('1.0.0')).toBeInTheDocument()
    expect(await screen.findByText('Pool garage runs 2 of 3 replicas.')).toBeInTheDocument()
    expect(screen.queryByText('Pool attic is away.')).not.toBeInTheDocument()
    expect(within(screen.getByTestId('figure-open-alerts')).getByText('1')).toBeInTheDocument()
    expect(screen.getByText('Spare')).toBeInTheDocument()
    expect(screen.queryByText(/different builds/)).not.toBeInTheDocument()
  })

  it('shows a lost replica with when it was last seen and names the differing builds', async () => {
    serve({
      ...healthy,
      pool: { ...healthy.pool, activeReplicas: 1 },
      replicas: [
        healthy.replicas![0],
        { ...healthy.replicas![1], state: 'NotResponding', build: '0.9.0' },
      ],
    })

    await render()

    const lost = await screen.findByTestId('replica-two')
    expect(within(lost).getByText('Not responding')).toBeInTheDocument()
    expect(lost).toHaveTextContent(/Last seen/)
    expect(screen.getByTestId('replica-one')).not.toHaveTextContent(/Last seen/)
    expect(within(screen.getByTestId('figure-replicas')).getByText('1 of 2')).toBeInTheDocument()
    expect(screen.getByText('The replicas of this pool run different builds: 0.9.0, 1.0.0.')).toBeInTheDocument()
  })

  it('lists the instances without a replica and says so when the placement could not be read', async () => {
    serve({ ...healthy, placementReadable: false, instances: healthy.instances.map((instance) => ({ ...instance, replicaKey: null })) })

    await render()

    expect(await screen.findByText('Which replica runs each plugin could not be read.')).toBeInTheDocument()
    expect(screen.getByText('Plugins of this pool')).toBeInTheDocument()
    expect(screen.getByText('Lamp bridge')).toBeInTheDocument()
    expect(within(screen.getByTestId('replica-one')).queryByText('Lamp bridge')).not.toBeInTheDocument()
    expect(screen.queryByText('No plugin runs on this replica.')).not.toBeInTheDocument()
  })

  it('says what could not be read for a pool that is not connected', async () => {
    serve({
      ...healthy,
      pool: { ...healthy.pool, connected: false, build: null, activeReplicas: null },
      replicas: null,
      instances: healthy.instances.map((instance) => ({ ...instance, state: null, healthStatus: null, faultCode: null, faultMessage: null, replicaKey: null })),
      statesReadable: false,
      placementReadable: false,
    })

    await render()

    expect(await screen.findByText('Not connected')).toBeInTheDocument()
    expect(screen.getByText('The replicas of this pool could not be read.')).toBeInTheDocument()
    expect(screen.getByText('The state of the plugins could not be read.')).toBeInTheDocument()
    expect(within(screen.getByTestId('figure-replicas')).getByText('Unknown')).toBeInTheDocument()
    expect(within(screen.getByTestId('figure-instances')).getByText('Unknown')).toBeInTheDocument()
    expect(screen.getByText('Bell bridge')).toBeInTheDocument()
  })

  it('says the pool was not found and links back to the list', async () => {
    server.use(http.get('/api/plugins/pools/garage/details', () =>
      HttpResponse.json({ title: 'Not found', status: 404 }, { status: 404 })))

    await render()

    expect(await screen.findByText('Pool not found.')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Back to pools' })).toHaveAttribute('href', '/app/admin/plugin-pools')
  })

  it('shows only the restricted notice without integrations.manage', async () => {
    await renderApp({ path: PATH, user: buildUser([]) })

    expect(await screen.findByText('Plugin pool management is restricted')).toBeInTheDocument()
  })

  it('deletes the pool from the actions menu and returns to the list', async () => {
    let deleted = false
    serve(healthy)
    server.use(
      http.delete('/api/plugins/pools/garage', () => { deleted = true; return new HttpResponse(null, { status: 204 }) }),
      http.get('/api/plugins/pools', () => HttpResponse.json([])),
      http.get('/api/plugins/pools/unplaced', () => HttpResponse.json([])),
    )
    await render()

    await userEvent.click(await screen.findByRole('button', { name: 'More actions' }))
    await userEvent.click(screen.getByRole('menuitem', { name: 'Delete Garage pool' }))
    const dialog = await screen.findByRole('dialog', { name: 'Delete pool' })
    await userEvent.click(within(dialog).getByRole('button', { name: 'Delete' }))

    await waitFor(() => expect(screen.getByRole('button', { name: 'Deploy pool' })).toBeInTheDocument())
    expect(deleted).toBe(true)
  })
})

function alert(poolId: string, message: string) {
  return {
    id: poolId === 'garage' ? '33333333-3333-4333-8333-333333333333' : '44444444-4444-4444-8444-444444444444',
    kind: 'plugin.pool_degraded', box: 'PluginsAndWorkloads', lifecycle: 'Condition', severity: 'Warning', state: 'Open',
    active: true, message, fixHint: null, repairFlowId: null, docsPath: null, docsUrl: null, fixRoute: null,
    parameters: { poolId }, pluginInstanceId: null, occurrence: 1, occurrenceCount: 1,
    firstSeenAtUtc: '2026-05-21T08:00:00Z', lastSeenAtUtc: '2026-05-21T08:00:00Z', resolvedAtUtc: null,
    attentionEpoch: 0, attentionSinceUtc: '2026-05-21T08:00:00Z', needsAttention: false, suppressed: false,
    acknowledged: false, acknowledgedBy: null, acknowledgedAtUtc: null, suppressions: [], canAct: false, metadataJson: null,
  }
}
