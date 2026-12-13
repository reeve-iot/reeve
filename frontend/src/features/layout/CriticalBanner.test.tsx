import { act, cleanup, screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { alertPage, wireAlert } from '../../test/systemFixtures'
import type { RecoveryReplicaStatus, RecoveryStatusResponse } from '../../contracts/generated/ops'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

afterEach(() => {
  vi.restoreAllMocks()
  cleanup()
})

function replica(replicaId: string, overrides: Partial<RecoveryReplicaStatus> = {}): RecoveryReplicaStatus {
  return {
    replicaId,
    isCurrent: false,
    consecutiveFailures: 0,
    atAutoEngageThreshold: false,
    lastSuccessfulBootUtc: null,
    lastFailureUtc: null,
    lastFailureReason: null,
    ...overrides,
  }
}

function status(overrides: Partial<RecoveryStatusResponse> = {}): RecoveryStatusResponse {
  return {
    safeMode: false,
    reason: null,
    consecutiveFailures: 0,
    lastSuccessfulBootUtc: null,
    lastFailureUtc: null,
    lastFailureReason: null,
    replicaId: 'reeve-backend-0',
    autoEngageThreshold: 2,
    replicas: [replica('reeve-backend-0', { isCurrent: true })],
    ...overrides,
  }
}

function mockRecovery(statusOverrides: Partial<RecoveryStatusResponse> = {}) {
  vi.spyOn(apiClient.recovery, 'getStatus').mockResolvedValue(status(statusOverrides))
}

beforeAll(async () => {
  seedViewMode('advanced')
  mockRecovery({ safeMode: true, reason: 'CLI flag' })
  await warmUpRoute({ path: '/app/dashboard' }, (wait) => screen.findByTestId('safe-mode-banner', {}, wait))
  vi.restoreAllMocks()
})

let criticalAsks = 0

function seedViewMode(mode: 'basic' | 'advanced') {
  criticalAsks = 0
  useViewModeStore.setState({ mode })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () => HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: mode } })),
  )
}

async function settled() {
  await waitFor(() => expect(criticalAsks).toBeGreaterThan(0))
  await waitFor(() => expect(queryClient.isFetching()).toBe(0))
}

describe('CriticalBanner: safe mode', () => {
  beforeEach(() => seedViewMode('advanced'))

  afterEach(() => resetViewModeStore())

  it('does not render when no replica is in safe mode', async () => {
    mockRecovery()

    await renderApp({ path: '/app/dashboard' })

    expect(screen.queryByTestId('safe-mode-banner')).not.toBeInTheDocument()
  })

  it('renders the banner when status.safeMode is true', async () => {
    mockRecovery({ safeMode: true, reason: 'CLI flag' })

    await renderApp({ path: '/app/dashboard' })

    expect(await screen.findByTestId('safe-mode-banner')).toBeInTheDocument()
  })

  it('shows "Safe mode active" title in the banner', async () => {
    mockRecovery({ safeMode: true, consecutiveFailures: 2 })

    await renderApp({ path: '/app/dashboard' })

    const banner = await screen.findByTestId('safe-mode-banner')
    expect(banner).toBeInTheDocument()
    expect(banner).toHaveTextContent(/safe mode active/i)
  })

  it('shows the reason when present', async () => {
    mockRecovery({
      safeMode: true,
      reason: 'Auto-engaged after 2 consecutive boot failures.',
      consecutiveFailures: 2,
    })

    await renderApp({ path: '/app/dashboard' })

    const banner = await screen.findByTestId('safe-mode-banner')
    expect(banner).toHaveTextContent(/auto-engaged after 2 consecutive/i)
  })

  it('links to the Cluster tab, where the replicas can be restarted', async () => {
    mockRecovery({ safeMode: true, consecutiveFailures: 1 })

    await renderApp({ path: '/app/dashboard' })

    const banner = await screen.findByTestId('safe-mode-banner')
    const link = banner.querySelector('a')
    expect(link).not.toBeNull()
    expect(link?.getAttribute('href')).toBe('/app/system/cluster')
  })

  it('stays up when a HEALTHY replica answers the poll but a sibling is in safe mode', async () => {
    mockRecovery({
      safeMode: false,
      reason: null,
      replicaId: 'reeve-backend-0',
      replicas: [
        replica('reeve-backend-0', { isCurrent: true }),
        replica('reeve-backend-1', { consecutiveFailures: 2, atAutoEngageThreshold: true }),
      ],
    })

    await renderApp({ path: '/app/dashboard' })

    const banner = await screen.findByTestId('safe-mode-banner')
    expect(banner).toHaveTextContent(/safe mode active/i)
    expect(await screen.findByTestId('safe-mode-banner-replicas')).toHaveTextContent('reeve-backend-1')
  })
})

function isAttentionList(url: string) {
  const params = new URL(url).searchParams
  return params.get('needsAttention') === 'true' && !params.has('box') && !params.has('boxId')
}

function serveCritical(items: Record<string, unknown>[], asked: string[] = []) {
  server.use(
    http.get('/api/alerts', ({ request }) => {
      asked.push(request.url)
      const attention = isAttentionList(request.url)
      if (attention) criticalAsks += 1
      return HttpResponse.json(attention ? alertPage(items) : alertPage([]))
    }),
  )
}

describe('CriticalBanner: critical alerts', () => {
  beforeEach(() => {
    mockRecovery()
    seedViewMode('advanced')
  })

  afterEach(() => {
    resetViewModeStore()
  })

  it('is absent when no critical alert needs attention', async () => {
    serveCritical([])

    await renderApp({ path: '/app/dashboard' })

    await screen.findByRole('navigation', { name: /primary navigation/i })
    await settled()
    expect(screen.queryByTestId('critical-banner')).not.toBeInTheDocument()
  })

  it('names the critical alert and links to System status', async () => {
    serveCritical([wireAlert({ severity: 'Critical', message: 'Replica reeve-1 is in safe mode: plugin load failed twice.' })])

    await renderApp({ path: '/app/dashboard' })

    const banner = await screen.findByTestId('critical-banner')
    expect(banner).toHaveTextContent('Critical alert')
    expect(banner).toHaveTextContent('Replica reeve-1 is in safe mode: plugin load failed twice.')
    expect(banner.querySelector('a')).toHaveAttribute('href', '/app/system')
  })

  it('shares one alerts request with the navigation badge on a page load', async () => {
    const asked: string[] = []
    serveCritical([wireAlert({ severity: 'Critical' }), wireAlert({ severity: 'Warning' })], asked)

    await renderApp({ path: '/app/dashboard' })

    expect(await screen.findByTestId('critical-banner')).toHaveTextContent('Critical alert')
    await settled()
    expect(asked.filter(isAttentionList)).toHaveLength(1)
  })

  it('counts every critical alert, also those beyond the attention list it shows', async () => {
    server.use(http.get('/api/alerts', ({ request }) => {
      if (isAttentionList(request.url)) criticalAsks += 1
      return HttpResponse.json(isAttentionList(request.url)
        ? { ...alertPage([wireAlert({ severity: 'Critical' })], 14), criticalCount: 12 }
        : alertPage([]))
    }))

    await renderApp({ path: '/app/dashboard' })

    expect(await screen.findByTestId('critical-banner')).toHaveTextContent('12 critical alerts')
  })

  it('names at most three critical alerts and counts them all', async () => {
    serveCritical(Array.from({ length: 5 }, (_, i) => wireAlert({ severity: 'Critical', message: `Critical number ${i + 1}.` })))

    await renderApp({ path: '/app/dashboard' })

    const banner = await screen.findByTestId('critical-banner')
    expect(banner).toHaveTextContent('5 critical alerts')
    expect(banner).toHaveTextContent('Critical number 3.')
    expect(banner).not.toHaveTextContent('Critical number 4.')
  })

  it('counts several critical alerts', async () => {
    serveCritical([wireAlert({ severity: 'Critical' }), wireAlert({ severity: 'Critical' })])

    await renderApp({ path: '/app/dashboard' })

    expect(await screen.findByTestId('critical-banner')).toHaveTextContent('2 critical alerts')
  })

  it('comes down once the alert no longer needs attention', async () => {
    serveCritical([wireAlert({ severity: 'Critical', message: 'Disk of the replica is gone.' })])
    await renderApp({ path: '/app/dashboard' })
    expect(await screen.findByTestId('critical-banner')).toBeInTheDocument()

    serveCritical([])
    await act(async () => { await queryClient.invalidateQueries({ queryKey: queryKeys.alertsAll }) })

    await waitFor(() => expect(screen.queryByTestId('critical-banner')).not.toBeInTheDocument())
  })

  it('does not list the safe-mode alert a second time beside the safe-mode notice', async () => {
    mockRecovery({ safeMode: true, reason: 'CLI flag' })
    serveCritical([wireAlert({ kind: 'cluster.safe_mode', severity: 'Critical', message: 'Replica reeve-backend-0 is in safe mode: CLI flag.' })])

    await renderApp({ path: '/app/dashboard' })

    expect(await screen.findByTestId('safe-mode-banner')).toBeInTheDocument()
    await settled()
    expect(screen.queryByTestId('critical-banner')).not.toBeInTheDocument()
  })

  it('does not ask for critical alerts on behalf of a user who may not see System status', async () => {
    const asked: string[] = []
    server.use(
      http.get('/api/alerts', ({ request }) => {
        asked.push(request.url)
        return HttpResponse.json(alertPage([wireAlert({ severity: 'Critical' })]))
      }),
    )

    await renderApp({ path: '/app', user: buildUser(['devices.view', 'devices.control', 'rooms.view'], ['Household Member']) })

    await screen.findByRole('navigation', { name: /primary navigation/i })
    expect(asked.filter(isAttentionList)).toEqual([])
    expect(screen.queryByTestId('critical-banner')).not.toBeInTheDocument()
  })

  it('does not ask for the recovery status on behalf of a user without home.manage', async () => {
    const getStatus = vi.spyOn(apiClient.recovery, 'getStatus').mockResolvedValue(status())

    await renderApp({ path: '/app', user: buildUser(['devices.view', 'devices.control', 'rooms.view'], ['Household Member']) })

    await screen.findByRole('navigation', { name: /primary navigation/i })
    expect(getStatus).not.toHaveBeenCalled()
  })

  it('says only that an administrator is needed in Basic mode, without the detail, and links to System status', async () => {
    seedViewMode('basic')
    serveCritical([wireAlert({ severity: 'Critical', message: 'A secret detail of the cluster.' })])

    await renderApp({ path: '/app/dashboard' })

    const banner = await screen.findByTestId('critical-banner')
    expect(banner).toHaveTextContent("Reeve needs an administrator's attention")
    expect(banner).not.toHaveTextContent('secret detail')
    expect(banner.querySelector('a')).toHaveAttribute('href', '/app/system')
  })
})

describe('CriticalBanner: safe mode in Basic mode', () => {
  beforeEach(() => {
    seedViewMode('basic')
    serveCritical([])
  })

  afterEach(() => resetViewModeStore())

  it('is a one-line Critical banner to System status, without reason or replicas', async () => {
    mockRecovery({
      safeMode: true,
      reason: 'Auto-engaged after 2 consecutive boot failures.',
      replicas: [
        replica('reeve-backend-0', { isCurrent: true }),
        replica('reeve-backend-1', { consecutiveFailures: 2, atAutoEngageThreshold: true }),
      ],
    })

    await renderApp({ path: '/app/dashboard' })

    const banner = await screen.findByTestId('critical-banner')
    expect(banner).toHaveTextContent("Reeve needs an administrator's attention")
    expect(banner.querySelector('a')).toHaveAttribute('href', '/app/system')
    expect(banner).not.toHaveTextContent(/auto-engaged|reeve-backend-1|safe mode/i)
    expect(screen.queryByTestId('safe-mode-banner')).not.toBeInTheDocument()
    expect(screen.queryByTestId('safe-mode-banner-replicas')).not.toBeInTheDocument()
  })

  it('is one banner when safe mode and another Critical alert both apply', async () => {
    mockRecovery({ safeMode: true, reason: 'CLI flag' })
    serveCritical([wireAlert({ severity: 'Critical', message: 'Disk of the replica is gone.' })])

    await renderApp({ path: '/app/dashboard' })

    await screen.findByTestId('critical-banner')
    await settled()
    expect(screen.getAllByTestId('critical-banner')).toHaveLength(1)
    expect(screen.getByTestId('critical-banner')).not.toHaveTextContent('Disk of the replica')
  })

  it('is absent when no replica is in safe mode and nothing is Critical', async () => {
    mockRecovery()

    await renderApp({ path: '/app/dashboard' })

    await screen.findByRole('navigation', { name: /primary navigation/i })
    await settled()
    expect(screen.queryByTestId('critical-banner')).not.toBeInTheDocument()
  })
})
