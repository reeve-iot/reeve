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
  serveAlerts({})
  serveStatus(statusResponse({ boxes: [wireBox('cluster', 'Ok', '3 replicas running'), wireBox('plugins', 'Ok', '14 instances healthy')] }))
  await warmUpRoute(
    { path: '/app/system', user: buildUser(OPERATOR, ['Operator']) },
    (wait) => screen.findByTestId('system-status-line', {}, wait),
  )
})

function seedAdvancedHost() {
  useViewModeStore.setState({ mode: 'advanced' })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () => HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: 'advanced' } })),
  )
}

beforeEach(seedAdvancedHost)

afterEach(() => {
  resetViewModeStore()
})

function serveAlerts(options: { attention?: Record<string, unknown>[]; attentionTotal?: number; acknowledged?: number; snoozed?: number; silenced?: number }) {
  server.use(
    http.get('/api/alerts', ({ request }) => {
      const params = new URL(request.url).searchParams
      if (params.get('suppression') && params.get('state') !== 'Open') return HttpResponse.json(alertPage([], 999))
      if (params.get('suppression') === 'Snoozed') return HttpResponse.json(alertPage([], options.snoozed ?? 0))
      if (params.get('suppression') === 'Silenced') return HttpResponse.json(alertPage([], options.silenced ?? 0))
      if (params.get('needsAttention') === 'false') return HttpResponse.json(alertPage([], options.acknowledged ?? 0))
      const attention = options.attention ?? []
      return HttpResponse.json(alertPage(attention, options.attentionTotal ?? attention.length))
    }),
  )
}

function serveStatus(body: Record<string, unknown>) {
  server.use(http.get('/api/system/status', () => HttpResponse.json(body)))
}

function open(path = '/app/system', permissions = OPERATOR) {
  return renderApp({ path, user: buildUser(permissions, ['Operator']) })
}

describe('System status Overview', () => {
  it('reads All clear in a muted style and lists one line per box when nothing needs attention', async () => {
    serveAlerts({})
    serveStatus(statusResponse({ boxes: [wireBox('cluster', 'Ok', '3 replicas running'), wireBox('plugins', 'Ok', '14 instances healthy')] }))

    await open()

    const line = await screen.findByTestId('system-status-line')
    expect(line).toHaveTextContent('All clear')
    expect(line).toHaveAttribute('data-tone', 'clear')
    expect(screen.queryByTestId(/^alert-item-/)).not.toBeInTheDocument()
    expect(within(screen.getByTestId('box-cluster')).getByText('3 replicas running')).toBeInTheDocument()
    expect(within(screen.getByTestId('box-plugins')).getByText('14 instances healthy')).toBeInTheDocument()
    expect(screen.getByTestId('system-version')).toHaveTextContent('Reeve 5.4.1')
    expect(screen.getByTestId('system-sdk-version')).toHaveTextContent('SDK 1.4.0')
  })

  it('counts the replicas the cluster should have next to the version, leaving out replicas that are only history', async () => {
    serveAlerts({})
    serveStatus(statusResponse({
      boxes: [wireBox('cluster', 'Ok', '2 replicas running', {
        replicas: [wireReplica({ replicaId: 'reeve-0' }), wireReplica({ replicaId: 'reeve-1' }), wireReplica({ replicaId: 'reeve-2', expectedToReport: false })],
      })],
    }))

    await open()

    expect(await screen.findByTestId('system-version')).toHaveTextContent('Reeve 5.4.1 · 2 replicas')
  })

  it('shows the version alone when the viewer has no Cluster box to count from', async () => {
    serveAlerts({})
    serveStatus(statusResponse({ boxes: [wireBox('plugins', 'Ok', '14 instances healthy')] }))

    await open()

    expect(await screen.findByTestId('system-version')).toHaveTextContent(/^Reeve 5\.4\.1$/)
  })

  it('colours the line by the worst severity and lists the alerts that need attention', async () => {
    const critical = wireAlert({ severity: 'Critical', message: 'Replica reeve-1 is in safe mode.' })
    const warning = wireAlert({ severity: 'Warning', message: 'Two detached volumes await a decision.' })
    serveAlerts({ attention: [critical, warning] })
    serveStatus(statusResponse({ statusLine: '2 items need attention: 1 critical, 1 warning', boxes: [wireBox('cluster', 'Attention', '1 of 3 replicas in safe mode')] }))

    await open()

    const line = await screen.findByTestId('system-status-line')
    expect(line).toHaveTextContent('2 items need attention')
    expect(line).toHaveTextContent('1 critical, 1 warning')
    expect(line).toHaveAttribute('data-tone', 'error')
    const list = await screen.findByTestId(`alert-item-${critical.id}`)
    expect(list).toHaveTextContent('Replica reeve-1 is in safe mode.')
    expect(screen.getByTestId(`alert-item-${warning.id}`)).toHaveTextContent('Two detached volumes await a decision.')
  })

  it('names the box behind a count no alert explains, coloured by the severity the line names', async () => {
    serveAlerts({})
    serveStatus(statusResponse({
      statusLine: '2 items need attention: 1 critical, 1 warning',
      boxes: [wireBox('version', 'Attention', 'Replicas are running different Reeve versions'), wireBox('cluster', 'Attention', '1 of 3 replicas in safe mode'), wireBox('plugins', 'Ok', '14 instances healthy')],
    }))

    await open()

    const line = await screen.findByTestId('system-status-line')
    expect(line).toHaveAttribute('data-tone', 'error')
    expect(within(line).getByTestId('status-line-boxes')).toHaveTextContent(/^Needs attention in Cluster, Version$/)
  })

  it('shows only the first ten alerts and links to the Alerts tab for the rest', async () => {
    const attention = Array.from({ length: 10 }, () => wireAlert({ severity: 'Warning' }))
    serveAlerts({ attention, attentionTotal: 14 })
    serveStatus(statusResponse({ statusLine: '14 items need attention: 14 warnings' }))

    await open()

    const more = await screen.findByTestId('attention-more')
    expect(more).toHaveTextContent('Showing 10 of 14')
    expect(within(more).getByRole('link', { name: 'See all alerts' })).toHaveAttribute('href', '/app/system/alerts')
  })

  it('says the status is incomplete instead of claiming all clear', async () => {
    serveAlerts({})
    serveStatus(statusResponse({ statusLine: 'All clear · status incomplete: reeve-1', incomplete: ['reeve-1'] }))

    await open()

    expect(await screen.findByText('status incomplete: reeve-1')).toBeInTheDocument()
  })

  it('names a box that could not load by its title, and a silent replica by its id', async () => {
    serveAlerts({})
    serveStatus(statusResponse({ statusLine: 'All clear · status incomplete: reeve-1, security, delivery', incomplete: ['reeve-1'] }))

    await open()

    expect(await screen.findByText('status incomplete: reeve-1, Key ring, Delivery')).toBeInTheDocument()
  })

  it('puts boxes with a problem first, expanded, and keeps a healthy box to one collapsed line', async () => {
    serveAlerts({})
    serveStatus(statusResponse({
      boxes: [
        wireBox('plugins', 'Ok', '14 instances healthy'),
        wireBox('cluster', 'Attention', '1 of 2 replicas in safe mode', {
          replicas: [wireReplica({ replicaId: 'reeve-0' }), wireReplica({ replicaId: 'reeve-1', safeMode: true, safeModeReason: 'plugin load failed twice' })],
        }),
        wireBox('workloads', 'Ok', '6 workloads healthy'),
      ],
    }))

    await open()

    await screen.findByTestId('box-cluster')
    const order = within(screen.getByRole('main')).getAllByTestId(/^box-/).map((node) => node.getAttribute('data-testid'))
    expect(order).toEqual(['box-cluster', 'box-plugins', 'box-workloads'])
    expect(await screen.findByText('plugin load failed twice')).toBeVisible()
    expect(screen.getByText('Safe mode')).toBeInTheDocument()
  })

  it('opens a healthy box that has detail only on click', async () => {
    const user = setupUser()
    serveAlerts({})
    serveStatus(statusResponse({ boxes: [wireBox('cluster', 'Ok', '2 replicas running', { replicas: [wireReplica({ replicaId: 'reeve-0' }), wireReplica({ replicaId: 'reeve-1' })] })] }))

    await open()

    const toggle = await screen.findByRole('button', { name: /cluster/i })
    expect(toggle).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByText('reeve-1')).not.toBeInTheDocument()
    await user.click(toggle)
    expect(await screen.findByText('reeve-1')).toBeInTheDocument()
    expect(toggle).toHaveAttribute('aria-expanded', 'true')
  })

  it('links a box that needs attention and has no detail here to its alerts', async () => {
    serveAlerts({})
    serveStatus(statusResponse({ boxes: [wireBox('secrets', 'Attention', 'Provider vault-a is unhealthy on reeve-1')] }))

    await open()

    const link = await within(await screen.findByTestId('box-secrets')).findByRole('link', { name: 'Alerts' })
    expect(link).toHaveAttribute('href', '/app/system/alerts?box=Security')
  })

  it('shows one muted line for acknowledged, snoozed and silenced alerts', async () => {
    serveAlerts({ acknowledged: 4, snoozed: 1 })
    serveStatus(statusResponse())

    await open()

    expect(await screen.findByTestId('suppressed-line')).toHaveTextContent('4 acknowledged · 1 snoozed')
  })

  it('counts what the server filter counts, so an escalated snooze and more than 500 are both right', async () => {
    serveAlerts({ snoozed: 0, silenced: 640 })
    serveStatus(statusResponse())

    await open()

    const line = await screen.findByTestId('suppressed-line')
    expect(line).toHaveTextContent('640 silenced')
    expect(line).not.toHaveTextContent(/snoozed/)
    expect(within(line).getByRole('link', { name: 'Show' })).toHaveAttribute('href', '/app/system/alerts?filter=silenced')
  })

  it('shows only the boxes the server returned for the viewer, and nothing else', async () => {
    serveAlerts({})
    serveStatus(statusResponse({ boxes: [wireBox('egress', 'Ok', 'No denials in 24 hours')] }))

    await open('/app/system', ['egress.view'])

    await screen.findByTestId('box-egress')
    expect(screen.getAllByTestId(/^box-/)).toHaveLength(1)
    expect(screen.queryByTestId('box-cluster')).not.toBeInTheDocument()
  })

  it('sends a user who may see no box away from the page', async () => {
    serveAlerts({})
    serveStatus(statusResponse())

    const { router } = await open('/app/system', ['devices.view'])

    await waitFor(() => expect(router.state.location.pathname).not.toBe('/app/system'))
    expect(screen.queryByTestId('system-status-line')).not.toBeInTheDocument()
  })

  it('shows a loading state while the status is being read', async () => {
    serveAlerts({})
    let release: () => void = () => {}
    const held = new Promise<void>((resolve) => { release = resolve })
    server.use(http.get('/api/system/status', async () => { await held; return HttpResponse.json(statusResponse()) }))

    await open()

    expect(await screen.findByTestId('status-line-loading')).toBeInTheDocument()
    release()
    expect(await screen.findByTestId('system-status-line')).toHaveTextContent('All clear')
  })

  it('says the status could not be loaded, rather than all clear, and recovers on Retry', async () => {
    const user = setupUser()
    serveAlerts({})
    server.use(http.get('/api/system/status', () => HttpResponse.json({ title: 'Boom' }, { status: 500 })))

    await open()

    expect(await screen.findByText(/system status could not be loaded/i)).toBeInTheDocument()
    expect(screen.queryByText('All clear')).not.toBeInTheDocument()

    serveStatus(statusResponse({ statusLine: '1 item needs attention: 1 error' }))
    await user.click(screen.getByRole('button', { name: 'Retry' }))
    expect(await screen.findByTestId('system-status-line')).toHaveTextContent('1 item needs attention')
  })

  it('says the alerts could not be loaded, rather than that nothing needs attention', async () => {
    serveStatus(statusResponse())
    server.use(http.get('/api/alerts', () => HttpResponse.json({ title: 'Boom' }, { status: 500 })))

    await open()

    expect(await screen.findByText(/the alerts could not be loaded/i)).toBeInTheDocument()
    expect(screen.queryByText('Nothing needs attention')).not.toBeInTheDocument()
  })
})

describe('System status navigation', () => {
  it('puts the count of alerts that need attention on the Alerts tab and the nav entry', async () => {
    serveAlerts({ attention: [wireAlert({ severity: 'Error' }), wireAlert({ severity: 'Warning' })] })
    serveStatus(statusResponse({ statusLine: '2 items need attention: 1 error, 1 warning' }))

    await open()

    await waitFor(() => expect(screen.getByRole('tab', { name: /alerts/i })).toHaveTextContent('2'))
    const nav = screen.getByRole('navigation', { name: /primary navigation/i })
    await waitFor(() => expect(within(nav).getByTestId('system-sidebar-badge')).toHaveTextContent('2'))
  })

  it('offers no badge when nothing needs attention', async () => {
    serveAlerts({})
    serveStatus(statusResponse())

    await open()

    const nav = await screen.findByRole('navigation', { name: /primary navigation/i })
    await within(nav).findByRole('link', { name: /system status/i })
    expect(within(nav).queryByTestId('system-sidebar-badge')).not.toBeInTheDocument()
  })

  it('moves between the Overview and the Alerts tab', async () => {
    const user = setupUser()
    serveAlerts({})
    serveStatus(statusResponse())

    const { router } = await open()

    await user.click(await screen.findByRole('tab', { name: /alerts/i }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/app/system/alerts'))
    await user.click(screen.getByRole('tab', { name: /overview/i }))
    await waitFor(() => expect(router.state.location.pathname).toBe('/app/system'))
  })

  it('sends an address under the page that no tab owns to the Overview', async () => {
    serveAlerts({})
    serveStatus(statusResponse())

    const { router } = await open('/app/system/not-a-tab')

    await waitFor(() => expect(router.state.location.pathname).toBe('/app/system'))
    expect(await screen.findByRole('tab', { name: /overview/i })).toHaveAttribute('aria-selected', 'true')
  })

  it('has no Repairs entry in the nav', async () => {
    serveAlerts({})
    serveStatus(statusResponse())

    await open()

    const nav = await screen.findByRole('navigation', { name: /primary navigation/i })
    await within(nav).findByRole('link', { name: /system status/i })
    expect(within(nav).queryByRole('link', { name: /repairs/i })).not.toBeInTheDocument()
  })
})

describe('System status managed configuration', () => {
  it('lists the managed features and the last configuration error', async () => {
    serveAlerts({})
    serveStatus(statusResponse({
      managedFeatures: ['egress'],
      configurationError: { feature: 'egress', reason: 'The file is not valid JSON.', atUtc: '2026-07-01T10:00:00.000Z' },
    }))

    await open()

    const section = await screen.findByTestId('managed-configuration')
    expect(within(section).getByText('egress', { selector: '.MuiChip-label' })).toBeInTheDocument()
    expect(within(section).getByRole('alert')).toHaveTextContent(/The configuration of egress could not be applied: The file is not valid JSON\. No part of the change is applied; the last valid configuration stays in force\./)
  })

  it('shows the active snapshot, the waiting declaration and each replica error of a declared feature', async () => {
    serveAlerts({})
    const sha = 'a'.repeat(64)
    serveStatus(statusResponse({
      appliedSnapshots: [{
        feature: 'egress',
        declaredSha: 'b'.repeat(64),
        active: { version: 3, sha, activatedAtUtc: '2026-07-01T10:00:00.000Z' },
        pending: { sha: 'b'.repeat(64), code: 'fleet_not_agreed', reason: 'Replica r2 cannot use its declaration: Limit must be positive.', sinceUtc: '2026-07-01T11:00:00.000Z' },
        effects: null,
        released: null,
        replicas: [
          { replicaId: 'r1', declaredSha: 'b'.repeat(64), error: null },
          { replicaId: 'r2', declaredSha: null, error: 'Limit must be positive' },
        ],
      }],
    }))

    await open()

    const section = await screen.findByTestId('applied-snapshot-egress')
    expect(within(section).getByTestId('applied-snapshot-active')).toHaveTextContent(/Active version 3 \(aaaaaaaaaaaa\)/)
    expect(within(section).getByText(/Declared by most replicas: bbbbbbbbbbbb/)).toBeInTheDocument()
    expect(within(section).queryByText(/Declared on this replica/)).not.toBeInTheDocument()
    expect(within(section).getByTestId('applied-snapshot-pending')).toHaveTextContent(/A declared change is waiting: Replica r2 cannot use its declaration: Limit must be positive\./)
    expect(within(section).getByTestId('applied-snapshot-replica-error')).toHaveTextContent('r2: Limit must be positive')
    expect(within(section).queryByTestId('applied-snapshot-effects')).not.toBeInTheDocument()
    expect(within(section).queryByTestId('applied-snapshot-released')).not.toBeInTheDocument()
  })

  it('shows failing effects of the active version as their own state and not as a waiting declaration', async () => {
    serveAlerts({})
    serveStatus(statusResponse({
      appliedSnapshots: [{
        feature: 'egress',
        declaredSha: 'a'.repeat(64),
        active: { version: 3, sha: 'a'.repeat(64), activatedAtUtc: '2026-07-01T10:00:00.000Z' },
        pending: null,
        effects: { error: 'Token (vault:kv/app#token) cannot be resolved on this replica.', failingSinceUtc: '2026-07-01T11:00:00.000Z' },
        released: null,
        replicas: [],
      }],
    }))

    await open()

    const section = await screen.findByTestId('applied-snapshot-egress')
    expect(within(section).getByTestId('applied-snapshot-effects')).toHaveTextContent(/The activation effects of the active version are failing: Token \(vault:kv\/app#token\) cannot be resolved on this replica\./)
    expect(within(section).queryByTestId('applied-snapshot-pending')).not.toBeInTheDocument()
  })

  it('shows a release of the feature from management as a fact and not as a warning', async () => {
    serveAlerts({})
    serveStatus(statusResponse({
      appliedSnapshots: [{
        feature: 'egress',
        declaredSha: null,
        active: null,
        pending: null,
        effects: null,
        released: { replicaId: 'r2', atUtc: '2026-07-01T11:00:00.000Z' },
        replicas: [],
      }],
    }))

    await open()

    const section = await screen.findByTestId('applied-snapshot-egress')
    expect(within(section).getByTestId('applied-snapshot-released')).toHaveTextContent(/Released from management by replica r2/)
    expect(within(section).queryByRole('alert')).not.toBeInTheDocument()
  })

  it('words a file-level error as a file problem, not as a feature', async () => {
    serveAlerts({})
    serveStatus(statusResponse({
      managedFeatures: ['egress', 'object-storage'],
      configurationError: { feature: 'files', reason: 'Managed:Directory \'/etc/reeve\' holds a file that is not valid JSON.', atUtc: '2026-07-01T10:00:00.000Z' },
    }))

    await open()

    const alert = within(await screen.findByTestId('managed-configuration')).getByRole('alert')
    expect(alert).toHaveTextContent(/A file of the managed configuration could not be read/)
    expect(alert).not.toHaveTextContent(/configuration of files/)
  })

  it('shows the switches a section added after the start turns off, when no feature was managed at the start', async () => {
    serveAlerts({})
    serveStatus(statusResponse({
      capabilities: { cSharpScripting: true },
      capabilitiesAfterRestart: { cSharpScripting: false },
    }))

    await open()

    const capabilities = within(await screen.findByTestId('managed-configuration')).getByTestId('managed-capabilities')
    expect(capabilities).toHaveTextContent('C# scripting: available · off after restart')
  })

  it('shows whether the deployment left C# scripting on', async () => {
    serveAlerts({})
    serveStatus(statusResponse({ managedFeatures: ['capabilities'], capabilities: { cSharpScripting: false } }))

    await open()

    const section = await screen.findByTestId('managed-configuration')
    expect(within(section).getByTestId('managed-capabilities')).toHaveTextContent('C# scripting: turned off by the deployment')
  })

  it('marks a switch the deployment declared differently since the start as changing at the next restart', async () => {
    serveAlerts({})
    serveStatus(statusResponse({
      managedFeatures: ['capabilities'],
      capabilities: { cSharpScripting: true, pluginInstall: false, secretReveal: true },
      capabilitiesAfterRestart: { cSharpScripting: false, pluginInstall: true, secretReveal: true },
    }))

    await open()

    const capabilities = within(await screen.findByTestId('managed-configuration')).getByTestId('managed-capabilities')
    expect(capabilities).toHaveTextContent('C# scripting: available · off after restart')
    expect(capabilities).toHaveTextContent('Plugin install: turned off by the deployment · on after restart')
    expect(capabilities).toHaveTextContent(/Secret reveal: available(?! ·)/)
  })

  it('does not claim the last valid configuration is in force when only the local-login rule is held back', async () => {
    serveAlerts({})
    serveStatus(statusResponse({
      managedFeatures: ['oidc'],
      configurationError: { feature: 'oidc-local-login', reason: 'DisableLocalLogin is not applied; local login stays enabled', atUtc: '2026-07-01T10:00:00.000Z' },
    }))

    await open()

    const section = await screen.findByTestId('managed-configuration')
    expect(within(section).getByRole('alert')).toHaveTextContent(/DisableLocalLogin is not applied; local login stays enabled/)
    expect(within(section).getByRole('alert')).not.toHaveTextContent(/last valid/)
  })

  it('shows nothing about managed configuration when the response carries none', async () => {
    serveAlerts({})
    serveStatus(statusResponse())

    await open()

    await screen.findByTestId('system-status-line')
    expect(screen.queryByTestId('managed-configuration')).not.toBeInTheDocument()
  })
})
