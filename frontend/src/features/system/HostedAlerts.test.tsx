import { screen, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { filedAlerts, statusResponse, wireAlert, wireBox, wireReplica } from '../../test/systemFixtures'
import { INSTANCE_A, workloadsDetail } from '../../test/systemTabFixtures'
import { BOX_IDS, boxInfo } from './boxCatalog'
import { SYSTEM_TABS, SYSTEM_VIEW_PERMISSIONS } from './systemTabs'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

beforeAll(async () => {
  seedAdvancedHost()
  server.use(http.get('/api/system/status', () => HttpResponse.json(statusResponse({ boxes: [wireBox('egress', 'Ok', 'No denials')] }))))
  await warmUpRoute(
    { path: '/app/system/security', user: buildUser(ALL_PERMISSIONS, ['Operator']) },
    (wait) => screen.findByTestId('box-egress', {}, wait),
  )
})

function seedAdvancedHost() {
  useViewModeStore.setState({ mode: 'advanced' })
  queryClient.clear()
  server.use(http.get('/api/users/me/preferences', () => HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } })))
}

beforeEach(seedAdvancedHost)

afterEach(() => {
  resetViewModeStore()
})

const ALL_PERMISSIONS = [...SYSTEM_VIEW_PERMISSIONS, 'workloads.approve']
const WALK = BOX_IDS.flatMap((id) => (['Attention', 'Unavailable'] as const)
  .filter((state) => id !== 'roll' || state === 'Attention')
  .map((state) => ({ id, state, area: boxInfo(id).area })))
const kindUnder = (id: string) => (id === 'roll' ? 'workload.rollback_failed' : 'test.filed_under_box')

describe('Alerts a tab badge counts', () => {
  it.each(WALK)('shows an alert filed under the $id box once when the box is $state', async ({ id, state, area }) => {
    const tab = SYSTEM_TABS.find((candidate) => candidate.area === area)!
    const message = `Alert filed under ${id} while ${state}.`
    const alert = wireAlert({ kind: kindUnder(id), box: area, severity: 'Warning', lifecycle: 'Event', message })
    const boxes = [
      ...(id === 'roll' ? [] : [wireBox(id, state, state === 'Attention' ? '1 item needs attention' : 'Reports are unavailable')]),
      ...(area === 'Cluster' && id !== 'cluster' ? [wireBox('cluster', 'Ok', '1 replicas', { replicas: [wireReplica()] })] : []),
    ]
    server.use(filedAlerts([{ boxId: id, alert }]), http.get('/api/system/status', () => HttpResponse.json(statusResponse({ boxes }))))

    await renderApp({ path: `/app/system/${tab.path}`, user: buildUser(ALL_PERMISSIONS, ['Operator']) })

    expect(await screen.findByText(message)).toBeInTheDocument()
    expect(screen.getAllByText(message)).toHaveLength(1)
    if (area !== 'Cluster') expect(within(await screen.findByTestId(`box-${id}`)).getByText(message)).toBeInTheDocument()
  })

  it('shows no alert under a box that is healthy, because the server asks it for none', async () => {
    const alert = wireAlert({ kind: 'test.filed_under_box', box: 'Security', message: 'Hidden under a healthy box.' })
    server.use(filedAlerts([{ boxId: 'egress', alert }]), http.get('/api/system/status', () => HttpResponse.json(statusResponse({ boxes: [wireBox('egress', 'Ok', 'No denials')] }))))

    await renderApp({ path: '/app/system/security', user: buildUser(ALL_PERMISSIONS, ['Operator']) })

    await screen.findByTestId('box-egress')
    expect(screen.queryByText('Hidden under a healthy box.')).not.toBeInTheDocument()
  })
})

const NATIVE_ALERT = '55555555-5555-4555-8555-555555555555'
const SECURITY = ['secrets.bind', 'integrations.manage', 'egress.view', 'home.manage']
const PLUGINS = ['integrations.manage', 'workloads.approve']
const NATIVE_LINES = [
  {
    name: 'a replica in safe mode', path: 'cluster', permissions: ['home.manage'], box: 'cluster', kind: 'cluster.safe_mode', parameters: { replica: 'reeve-1' },
    detail: (present: boolean) => ({ replicas: [wireReplica({ replicaId: 'reeve-1', safeMode: present, safeModeReason: present ? 'plugin load failed twice' : null })] }),
  },
  {
    name: 'a replica failing to boot', path: 'cluster', permissions: ['home.manage'], box: 'cluster', kind: 'cluster.boot_failing', parameters: { replica: 'reeve-1' },
    detail: (present: boolean) => ({ replicas: [wireReplica({ replicaId: 'reeve-1', consecutiveFailures: present ? 3 : 0, lastFailureReason: present ? 'plugin load failed' : null, lastFailureUtc: present ? '2026-05-22T10:00:00Z' : null })] }),
  },
  {
    name: 'an unhealthy secret provider', path: 'security', permissions: SECURITY, box: 'secrets', kind: 'secrets.provider_unhealthy', parameters: { providerId: 'vault' },
    detail: (present: boolean) => ({
      providers: [{ replicaId: 'reeve-1', providerId: 'vault', status: present ? 'Unhealthy' : 'Healthy', reason: present ? 'token expired' : null, checkedAtUtc: '2026-05-22T10:00:00Z' }],
      unresolvedSecretReferences: 0, unresolvedSecretReferencesScannedAtUtc: null,
    }),
  },
  {
    name: 'a faulted plugin instance', path: 'plugins', permissions: PLUGINS, box: 'plugins', kind: 'plugin.load_fault', parameters: { pluginInstanceId: INSTANCE_A },
    detail: (present: boolean) => ({ faults: present ? [{ replicaId: 'reeve-1', instanceId: INSTANCE_A, pluginTypeId: 'matter', message: 'Assembly failed to load' }] : [], waitingForSecrets: [] }),
  },
  {
    name: 'a plugin instance waiting for a secret', path: 'plugins', permissions: PLUGINS, box: 'plugins', kind: 'plugin.secret_unreadable', parameters: { pluginInstanceId: INSTANCE_A },
    detail: (present: boolean) => ({ faults: [], waitingForSecrets: present ? [{ replicaId: 'reeve-1', instanceId: INSTANCE_A, reason: 'vault is down' }] : [] }),
  },
  {
    name: 'the unresolved secret references', path: 'security', permissions: SECURITY, box: 'secrets', kind: 'secrets.references_unresolved', parameters: {},
    detail: (present: boolean) => ({ providers: [], unresolvedSecretReferences: present ? 3 : 0, unresolvedSecretReferencesScannedAtUtc: null }),
  },
  {
    name: 'the detached volumes awaiting a decision', path: 'plugins', permissions: PLUGINS, box: 'workloads', kind: 'workload.volumes_awaiting_decision', parameters: {},
    detail: (present: boolean) => workloadsDetail({ volumesAwaitingDecision: present ? 2 : 0 }),
  },
] as const

describe('Alerts a line of a box stands for', () => {
  function serve(line: (typeof NATIVE_LINES)[number], present: boolean, message: string) {
    server.use(
      filedAlerts([{ boxId: line.box, alert: wireAlert({ id: NATIVE_ALERT, kind: line.kind, box: boxInfo(line.box).area, severity: 'Error', parameters: line.parameters, message }) }]),
      http.get('/api/system/status', () => HttpResponse.json(statusResponse({ boxes: [wireBox(line.box, 'Attention', '1 item needs attention', line.detail(present))] }))),
      http.get('/api/plugins/instances', () => HttpResponse.json([])),
    )
  }

  it.each(NATIVE_LINES)('$name is marked with its alert and not listed a second time', async (line) => {
    serve(line, true, `Message of ${line.kind}.`)

    await renderApp({ path: `/app/system/${line.path}`, user: buildUser(line.permissions, ['Operator']) })

    const mark = await screen.findByTestId(`native-alert-${NATIVE_ALERT}`)
    expect(within(mark).getByText('Alert · Error')).toBeInTheDocument()
    expect(within(mark).getByRole('link')).toHaveAttribute('href', expect.stringContaining('/app/system/alerts?box='))
    expect(screen.queryByText(`Message of ${line.kind}.`)).not.toBeInTheDocument()
  })

  it.each(NATIVE_LINES)('$name that no line shows is listed as an alert row', async (line) => {
    serve(line, false, `Message of ${line.kind}.`)

    await renderApp({ path: `/app/system/${line.path}`, user: buildUser(line.permissions, ['Operator']) })

    expect(await screen.findByText(`Message of ${line.kind}.`)).toBeInTheDocument()
    expect(screen.queryByTestId(`native-alert-${NATIVE_ALERT}`)).not.toBeInTheDocument()
  })

  it('lists the alert of a pool that is not connected as a row beside the issue of its instance, which no line claims', async () => {
    const message = "The pool 'garage' is not available on reeve-0: it has not been available since the backend started. Plugin instances waiting for it: 1."
    server.use(
      filedAlerts([{ boxId: 'plugins', alert: wireAlert({ id: NATIVE_ALERT, kind: 'plugin.pool_not_connected', box: boxInfo('plugins').area, severity: 'Error', parameters: { poolId: 'garage' }, message }) }]),
      http.get('/api/system/status', () => HttpResponse.json(statusResponse({
        boxes: [wireBox('plugins', 'Attention', '1 item needs attention', {
          faults: [],
          waitingForSecrets: [],
          unhealthy: [{ replicaId: null, instanceId: INSTANCE_A, healthStatus: 'Faulted', message: "The pool 'garage' that runs this plugin is not connected.", cause: 'Pool' }],
        })],
      }))),
      http.get('/api/plugins/instances', () => HttpResponse.json([])),
    )

    await renderApp({ path: '/app/system/plugins', user: buildUser(PLUGINS, ['Operator']) })

    expect(await screen.findByText(message)).toBeInTheDocument()
    expect(screen.getByText("The pool 'garage' that runs this plugin is not connected.")).toBeInTheDocument()
    expect(screen.queryByTestId(`native-alert-${NATIVE_ALERT}`)).not.toBeInTheDocument()
  })

  it('lists the load fault alert of an instance whose issue reads the pool as a row and marks no line with it', async () => {
    const message = 'Message of plugin.load_fault.'
    server.use(
      filedAlerts([{ boxId: 'plugins', alert: wireAlert({ id: NATIVE_ALERT, kind: 'plugin.load_fault', box: boxInfo('plugins').area, severity: 'Error', parameters: { pluginInstanceId: INSTANCE_A }, message }) }]),
      http.get('/api/system/status', () => HttpResponse.json(statusResponse({
        boxes: [wireBox('plugins', 'Attention', '1 item needs attention', {
          faults: [],
          waitingForSecrets: [],
          unhealthy: [{ replicaId: null, instanceId: INSTANCE_A, healthStatus: 'Faulted', message: "The pool 'default' that runs this plugin is not running.", cause: 'Pool' }],
        })],
      }))),
      http.get('/api/plugins/instances', () => HttpResponse.json([])),
    )

    await renderApp({ path: '/app/system/plugins', user: buildUser(PLUGINS, ['Operator']) })

    expect(await screen.findByText(message)).toBeInTheDocument()
    expect(screen.getByText("The pool 'default' that runs this plugin is not running.")).toBeInTheDocument()
    expect(screen.queryByTestId(`native-alert-${NATIVE_ALERT}`)).not.toBeInTheDocument()
  })

  it('marks an alert once however many replicas report the same provider unhealthy', async () => {
    const report = (replicaId: string) => ({ replicaId, providerId: 'vault', status: 'Unhealthy', reason: 'token expired', checkedAtUtc: '2026-05-22T10:00:00Z' })
    server.use(
      filedAlerts([{ boxId: 'secrets', alert: wireAlert({ id: NATIVE_ALERT, kind: 'secrets.provider_unhealthy', box: 'Security', severity: 'Error', parameters: { providerId: 'vault' } }) }]),
      http.get('/api/system/status', () => HttpResponse.json(statusResponse({
        boxes: [wireBox('secrets', 'Attention', '1 item needs attention', { providers: [report('reeve-0'), report('reeve-1')], unresolvedSecretReferences: 0, unresolvedSecretReferencesScannedAtUtc: null })],
      }))),
    )

    await renderApp({ path: '/app/system/security', user: buildUser(SECURITY, ['Operator']) })

    await screen.findByTestId(`native-alert-${NATIVE_ALERT}`)
    expect(screen.getAllByTestId(`native-alert-${NATIVE_ALERT}`)).toHaveLength(1)
  })
})
