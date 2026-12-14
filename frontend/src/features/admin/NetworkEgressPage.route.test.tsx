import { screen, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'
import { buildUser } from '../../test/fixtures'
import { queryClient } from '../../lib/queryClient'
import { server } from '../../test/server'
import type { ViewMode } from '../viewMode/viewMode'
import { resetViewModeStore, useViewModeStore } from '../viewMode/viewModeStore'

function seedViewMode(mode: ViewMode) {
  useViewModeStore.setState({ mode })
  queryClient.clear()
  server.use(
    http.get('/api/users/me/preferences', () =>
      HttpResponse.json({ favoriteDeviceIds: [], customProperties: { viewMode: mode } }),
    ),
  )
}

beforeAll(async () => {
  seedViewMode('advanced')
  await warmUpRoute(
    { path: '/app/admin/egress', user: buildUser(['egress.view', 'egress.manage']) },
    (wait) => screen.findByText('api.weather.example', {}, wait),
  )
})

beforeAll(async () => {
  seedViewMode('advanced')
  await warmUpRoute(
    { path: '/app/admin/users', user: buildUser(['users.manage', 'roles.manage', 'egress.view']) },
    (wait) => screen.findByRole('link', { name: /network egress/i }, wait),
  )
})

afterEach(() => {
  resetViewModeStore()
})

describe('Network egress route + nav', () => {
  beforeEach(() => {
    seedViewMode('advanced')
  })

  it('renders the page at /app/admin/egress for egress.view', async () => {
    await renderApp({
      path: '/app/admin/egress',
      user: buildUser(['egress.view', 'egress.manage']),
    })
    expect(await screen.findByRole('tab', { name: /allowlist/i }, { timeout: 10000 })).toBeInTheDocument()
  }, 120000)

  it('shows the Network Egress nav item for egress.view (Access group active)', async () => {
    await renderApp({
      path: '/app/admin/users',
      user: buildUser(['users.manage', 'roles.manage', 'egress.view']),
    })
    expect(
      await screen.findByRole('link', { name: /network egress/i }, { timeout: 10000 }),
    ).toBeInTheDocument()
  }, 120000)

  it('hides the Network Egress nav item without egress.view', async () => {
    await renderApp({
      path: '/app/admin/users',
      user: buildUser(['users.manage', 'roles.manage']),
    })
    await screen.findByRole('link', { name: /users & roles/i }, { timeout: 10000 })
    expect(screen.queryByRole('link', { name: /network egress/i })).not.toBeInTheDocument()
  }, 120000)

  it('hides the whole Access group in Basic even for an egress.view holder', async () => {
    seedViewMode('basic')
    await renderApp({
      path: '/app/admin/users',
      user: buildUser(['users.manage', 'roles.manage', 'egress.view']),
    })

    const navigation = await screen.findByRole(
      'navigation',
      { name: /primary navigation/i },
      { timeout: 10000 },
    )

    expect(within(navigation).queryByRole('link', { name: /network egress/i })).not.toBeInTheDocument()
    expect(within(navigation).queryByRole('link', { name: /users & roles/i })).not.toBeInTheDocument()
  }, 120000)
})
