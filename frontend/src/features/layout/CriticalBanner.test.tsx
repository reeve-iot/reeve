import { act, cleanup, screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { queryClient } from '../../lib/queryClient'
import { queryKeys } from '../../lib/queryKeys'
import { buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { alertPage, wireAlert } from '../../test/systemFixtures'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

afterEach(cleanup)

beforeAll(async () => {
  seedViewMode('advanced')
  serveCritical([wireAlert({ severity: 'Critical' })])
  await warmUpRoute({ path: '/app/dashboard' }, (wait) => screen.findByTestId('critical-banner', {}, wait))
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

describe('CriticalBanner', () => {
  beforeEach(() => seedViewMode('advanced'))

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
    serveCritical([wireAlert({ severity: 'Critical', message: 'Disk of the replica is gone.' })])

    await renderApp({ path: '/app/dashboard' })

    const banner = await screen.findByTestId('critical-banner')
    expect(banner).toHaveTextContent('Critical alert')
    expect(banner).toHaveTextContent('Disk of the replica is gone.')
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
