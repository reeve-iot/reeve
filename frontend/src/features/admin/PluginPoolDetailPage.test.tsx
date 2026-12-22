import { act, screen, waitFor, within } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { http, HttpResponse } from 'msw'
import { beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { buildUser } from '../../test/fixtures'
import type { PluginPoolDetailsResponse } from '../../contracts/generated/plugins'
import type { WorkloadLogsResponse } from '../../contracts/generated/workloads'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { workloadQueryKeys } from '../workloads/queryKeys'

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
    { instanceId: lampId, name: 'Lamp bridge', pluginTypeId: 'zigbee', enabled: true, state: 'Running', healthStatus: 'Healthy', healthMessage: null, faultCode: null, faultMessage: null, replicaKey: 'one', failedStarts: null, nextStartAt: null },
    { instanceId: bellId, name: 'Bell bridge', pluginTypeId: 'zigbee', enabled: true, state: 'Failed', healthStatus: null, healthMessage: null, faultCode: 'start_failed', faultMessage: 'No port', replicaKey: 'one', failedStarts: null, nextStartAt: null },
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
      HttpResponse.json({ title: 'Not found', status: 404, errorCode: 'pool_unknown' }, { status: 404 })))

    await render()

    expect(await screen.findByText('Pool not found.')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'Back to pools' })).toHaveAttribute('href', '/app/admin/plugin-pools')
  })

  it('keeps the loaded pool and an open dialog when a later read answers a 404 without a code', async () => {
    serve(healthy)
    await render()
    await userEvent.click(await screen.findByRole('button', { name: 'More actions' }))
    await userEvent.click(screen.getByRole('menuitem', { name: 'Delete Garage pool' }))
    await screen.findByRole('dialog', { name: 'Delete pool' })
    server.use(http.get('/api/plugins/pools/garage/details', () =>
      HttpResponse.json({ title: 'Not found', status: 404 }, { status: 404 })))

    await act(() => queryClient.refetchQueries({ queryKey: queryKeys.pluginPoolDetails('garage') }))

    expect(await screen.findByText('The pool is unavailable')).toBeInTheDocument()
    expect(screen.getByRole('dialog', { name: 'Delete pool' })).toBeInTheDocument()
    expect(screen.getByTestId('replica-one')).toBeInTheDocument()
    expect(screen.queryByText('Pool not found.')).not.toBeInTheDocument()
  })

  it('shows the deployment with its cause and the log of the first replica for a pool with two', async () => {
    serveDeployed('docker', { providerAvailable: true, lines: [logLine('pool started')], truncated: false, message: null })

    await render()

    const deployment = await screen.findByTestId('pool-section-deployment')
    expect(await within(deployment).findByText('Reason: HealthCheckFailing')).toBeInTheDocument()
    expect(within(deployment).getByText('The pod does not answer.')).toBeInTheDocument()
    expect(within(deployment).getByRole('button', { name: 'Stop Garage pool' })).toBeInTheDocument()
    const logs = screen.getByTestId('pool-section-logs')
    expect(await within(logs).findByText('pool started')).toBeInTheDocument()
    expect(within(logs).getByRole('combobox', { name: 'Replica' })).toHaveTextContent('pool-a')
    expect(within(logs).queryByText('The log comes from one replica of the pool only.')).not.toBeInTheDocument()
    expect(within(logs).getAllByText('Logs')).toHaveLength(1)
  })

  it('offers the listed host names once each, in order, and marks those that are only gone', async () => {
    const [one, two] = healthy.replicas!
    serveDeployed('docker', quietLogs, {
      replicas: [
        { ...two, key: 'old-b', state: 'Dead' },
        one,
        two,
        { ...one, key: 'old-c', hostName: 'pool-c', state: 'Dead' },
      ],
    })
    await render()

    await userEvent.click(await screen.findByRole('combobox', { name: 'Replica' }))

    expect(screen.getAllByRole('option').map((option) => option.textContent)).toEqual(['pool-b', 'pool-a', 'pool-c (gone)'])
    expect(screen.getByRole('option', { name: 'pool-b' })).toHaveAttribute('aria-selected', 'true')
  })

  it('keeps the chosen replica when the list changes, also after it left the list', async () => {
    const asked: (string | null)[] = []
    serveDeployed('docker', quietLogs)
    server.use(http.get(`/api/workloads/${deployedWorkloadId}/logs`, ({ request }) => {
      const replica = new URL(request.url).searchParams.get('replica')
      asked.push(replica)
      return HttpResponse.json({ ...quietLogs, lines: [logLine(`log of ${replica}`)] })
    }))
    await render()
    const select = await screen.findByRole('combobox', { name: 'Replica' })
    await userEvent.click(select)
    await userEvent.click(screen.getByRole('option', { name: 'pool-b' }))
    expect(await screen.findByText('log of pool-b')).toBeInTheDocument()

    serve({ ...healthy, pool: { ...healthy.pool, applicationId: deployedApplicationId }, replicas: [healthy.replicas![0]] })
    await act(() => queryClient.refetchQueries({ queryKey: queryKeys.pluginPoolDetails('garage') }))

    await waitFor(() => expect(select).toHaveTextContent('pool-b (gone)'))
    expect(screen.getByText('log of pool-b')).toBeInTheDocument()
    expect(new Set(asked)).toEqual(new Set(['pool-a', 'pool-b']))
  })

  it.each([
    ['says the log is of one replica when the replicas cannot be read', 2, null, true],
    ['shows neither a choice nor the note for a pool of one replica', 1, healthy.replicas, false],
  ] as const)('%s', async (_, replicaCount, replicas, noted) => {
    serveDeployed('docker', { ...quietLogs, lines: [logLine('pool started')] }, {
      pool: { ...healthy.pool, replicas: replicaCount },
      replicas: replicas && [...replicas],
    })

    await render()

    expect(await screen.findByText('pool started')).toBeInTheDocument()
    expect(screen.queryByRole('combobox', { name: 'Replica' })).not.toBeInTheDocument()
    expect(screen.queryByText('The log comes from one replica of the pool only.') !== null).toBe(noted)
  })

  it('offers no log and no session diagnostics for a pool in manual mode', async () => {
    serveDeployed('manual', { providerAvailable: false, lines: [], truncated: false, message: null })

    await render()

    expect(await screen.findByText('Logs are not streamed in manual mode')).toBeInTheDocument()
    expect(screen.queryByText('The log comes from one replica of the pool only.')).not.toBeInTheDocument()
    expect(screen.queryByText(/session diagnostics/)).not.toBeInTheDocument()
  })

  it('keeps what was typed into a setting when a later read of the deployment fails', async () => {
    serveDeployed('docker', { providerAvailable: true, lines: [], truncated: false, message: null })
    await render()
    await userEvent.click(await screen.findByRole('button', { name: 'Settings of Garage pool' }))
    await userEvent.type(await screen.findByLabelText(/Label/), 'north wall')
    server.use(http.get('/api/workloads/bbbbbbbb-0000-4000-8000-000000000001', () => new HttpResponse(null, { status: 503 })))

    await act(() => queryClient.refetchQueries({ queryKey: workloadQueryKeys.detail('bbbbbbbb-0000-4000-8000-000000000001') }))

    expect(await screen.findByText(/The state of the deployment could not be read/)).toBeInTheDocument()
    expect(screen.getByLabelText(/Label/)).toHaveValue('north wall')
  })

  it.each([
    ['one failed start whose next try is ahead', { state: 'Failed', failedStarts: 1, nextStartAt: '2099-05-21T08:00:00Z' }, /^1 failed start\. Next try May 21, 2099.*\.$/],
    ['failed starts whose next try has passed', { state: 'Failed', failedStarts: 3, nextStartAt: '2026-05-21T08:00:00Z' }, /^3 failed starts\. The next try is due\.$/],
    ['failed starts while it starts again', { state: 'Starting', failedStarts: 3, nextStartAt: null }, /^Starting again after 3 failed starts\.$/],
  ] as const)('says %s', async (_, failures, line) => {
    serve({ ...healthy, instances: [{ ...healthy.instances[0], ...failures }] })

    await render()

    const row = await screen.findByTestId(`instance-${lampId}`)
    expect(within(row).getByText((_text, element) => element?.tagName === 'P' && line.test(element.textContent ?? ''))).toBeInTheDocument()
  })

  it('says nothing about starts for an instance without a failed one', async () => {
    serve(healthy)

    await render()

    expect(await screen.findByTestId(`instance-${lampId}`)).not.toHaveTextContent(/failed start|next try/i)
  })

  it('counts a disabled instance without a state as disabled', async () => {
    serve({
      ...healthy,
      instances: [healthy.instances[0], { ...healthy.instances[1], enabled: false, state: null, faultCode: null, faultMessage: null, replicaKey: null }],
    })

    await render()

    expect(within(await screen.findByTestId('figure-instances')).getByText('1 running, 1 disabled')).toBeInTheDocument()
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

function logLine(text: string) {
  return { text, atUtc: null, isRestartMarker: false, isGapMarker: false }
}

const deployedApplicationId = 'aaaaaaaa-0000-4000-8000-000000000001'
const deployedWorkloadId = 'bbbbbbbb-0000-4000-8000-000000000001'
const quietLogs: WorkloadLogsResponse = { providerAvailable: true, lines: [], truncated: false, message: null }

function serveDeployed(provider: 'docker' | 'manual', logs: WorkloadLogsResponse, changes: Partial<PluginPoolDetailsResponse> = {}) {
  const applicationId = deployedApplicationId
  const workloadInstanceId = deployedWorkloadId
  const details = { ...healthy, ...changes }
  serve({ ...details, pool: { ...details.pool, applicationId } })
  server.use(
    http.get('/api/applications', () => HttpResponse.json([{
      id: applicationId,
      typeId: 'plugin-pool',
      displayName: 'Garage pool',
      enabled: true,
      createdAtUtc: '2026-05-21T08:00:00Z',
      version: '1.0.0',
      deploymentJson: JSON.stringify({
        schemaVersion: 1,
        workloads: [{
          id: 'plugin-pool',
          parameters: [{ name: 'label', type: 'string', displayName: 'Label' }],
        }],
      }),
      availableVersion: null,
      updateIntentId: null,
      workloads: [{ workloadInstanceId, workloadId: 'plugin-pool', state: 'Degraded' }],
    }])),
    http.get(`/api/workloads/${workloadInstanceId}`, () => HttpResponse.json({
      instance: {
        id: workloadInstanceId,
        pluginInstanceId: applicationId,
        pluginTypeId: 'plugin-pool',
        workloadId: 'plugin-pool',
        kind: null,
        provider,
        state: 'Degraded',
        stateReason: 'HealthCheckFailing',
        stateMessage: 'The pod does not answer.',
        provisioningPercent: null,
        desiredSpecHash: 'spec-1',
        appliedSpecHash: 'spec-1',
        degradations: [],
        observeOnly: false,
        restartCount: 0,
        lastHealthyAtUtc: null,
        resolvedParameters: {},
      },
      status: null,
      recentEvents: [],
      reservedParameters: [],
    })),
    http.get(`/api/workloads/${workloadInstanceId}/logs`, () => HttpResponse.json(logs)),
  )
}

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
