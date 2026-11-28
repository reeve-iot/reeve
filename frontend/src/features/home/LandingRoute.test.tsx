import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { act, cleanup, screen, waitFor } from '@testing-library/react'
import { renderWithTheme } from '../../test/render'
import { createMemoryRouter, Navigate, Outlet, RouterProvider, type RouteObject } from 'react-router-dom'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import type { ReactElement } from 'react'

import { http, HttpResponse } from 'msw'

import { apiClient } from '../../lib/api'
import { server } from '../../test/server'
import { alertPage, wireAlert } from '../../test/systemFixtures'
import { buildUser } from '../../test/fixtures'
import { resetAuthStore, useAuthStore } from '../auth/authStore'
import { RequireAuth } from '../auth/RequireAuth'
import { endSession } from '../auth/endSession'
import { VIEW_MODE_STORAGE_KEY, type ViewMode } from '../viewMode/viewMode'
import { resetViewModeStore } from '../viewMode/viewModeStore'
import { useDeepLinkConsumesCriticalLanding } from './criticalLanding'
import { LandingRoute } from './LandingRoute'

function createMemoryStorage(): Storage {
  const entries = new Map<string, string>()
  return {
    get length() {
      return entries.size
    },
    key: (index: number) => [...entries.keys()][index] ?? null,
    getItem: (key: string) => entries.get(key) ?? null,
    setItem: (key: string, value: string) => {
      entries.set(key, String(value))
    },
    removeItem: (key: string) => {
      entries.delete(key)
    },
    clear: () => {
      entries.clear()
    },
  } as Storage
}

let storage: Storage

function seedMode(mode: ViewMode) {
  storage.setItem(VIEW_MODE_STORAGE_KEY, mode)
  resetViewModeStore()
  vi.mocked(apiClient.users.getMyPreferences).mockResolvedValue({
    favoriteDeviceIds: [],
    customProperties: { viewMode: mode },
  })
}

const GREETING = /^Good (morning|afternoon|evening|night)$/

const ADVANCED_OPERATOR_PERMISSIONS = ['integrations.manage']

const BASIC_RESIDENT_PERMISSIONS = ['devices.view', 'devices.control', 'rooms.view']

function authenticate(permissions: string[]) {
  useAuthStore.getState().setAuthenticated(buildUser(permissions, ['Test']))
}

const DASHBOARD_MARKER = 'dashboard-route-marker'

function renderLanding(element: ReactElement = <LandingRoute />) {
  const routes: RouteObject[] = [
    { path: '/before', element: <div>before-landing</div> },
    {
      path: '/app',
      children: [
        { index: true, element },
        { path: 'dashboard', element: <div data-testid={DASHBOARD_MARKER}>Dashboard</div> },
      ],
    },
  ]
  const router = createMemoryRouter(routes, { initialEntries: ['/before', '/app'], initialIndex: 1 })
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  const result = renderWithTheme(
    <QueryClientProvider client={client}>
      <RouterProvider router={router} />
    </QueryClientProvider>,
  )
  return { ...result, router, client }
}

function renderLandingUnderRequireAuth() {
  const routes: RouteObject[] = [
    { path: '/before', element: <div>before-landing</div> },
    { path: '/login', element: <div>login-page</div> },
    {
      path: '/app',
      element: <RequireAuth />,
      children: [
        { index: true, element: <LandingRoute /> },
        { path: 'dashboard', element: <div data-testid={DASHBOARD_MARKER}>Dashboard</div> },
      ],
    },
  ]
  const router = createMemoryRouter(routes, { initialEntries: ['/before', '/app'], initialIndex: 1 })
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  const result = renderWithTheme(
    <QueryClientProvider client={client}>
      <RouterProvider router={router} />
    </QueryClientProvider>,
  )
  return { ...result, router, client }
}

beforeEach(() => {
  storage = createMemoryStorage()
  vi.stubGlobal('localStorage', storage)
  vi.stubGlobal('sessionStorage', createMemoryStorage())
  resetViewModeStore()
  resetAuthStore()

  vi.spyOn(apiClient.devices, 'getTypedDevices').mockResolvedValue([] as never)
  vi.spyOn(apiClient.users, 'getMyPreferences').mockResolvedValue({
    favoriteDeviceIds: [],
    customProperties: {},
  })
  vi.spyOn(apiClient.rooms, 'list').mockResolvedValue([] as never)
  vi.spyOn(apiClient.home, 'get').mockResolvedValue({ id: 'cccccccc-3333-4333-8333-cccccccccccc', name: 'Home', latitude: 0, longitude: 0, radiusMeters: 100, timeZoneId: 'Etc/UTC', createdAtUtc: '2026-01-01T00:00:00Z' } as never)
})

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  resetAuthStore()
  resetViewModeStore()
})

describe('Basic landing', () => {
  it('renders the room-grouped Start home at the landing route', async () => {
    seedMode('basic')
    authenticate(BASIC_RESIDENT_PERMISSIONS)

    const { router } = renderLanding()

    expect(await screen.findByRole('heading', { level: 1, name: GREETING })).toBeInTheDocument()
    expect(router.state.location.pathname).toBe('/app')
    expect(screen.queryByTestId(DASHBOARD_MARKER)).not.toBeInTheDocument()
  })
})

describe('Advanced landing', () => {
  it('redirects to the dashboard and renders no Start home', async () => {
    seedMode('advanced')
    authenticate(ADVANCED_OPERATOR_PERMISSIONS)

    const { router } = renderLanding()

    expect(await screen.findByTestId(DASHBOARD_MARKER)).toBeInTheDocument()
    await waitFor(() => expect(router.state.location.pathname).toBe('/app/dashboard'))
    expect(screen.queryByRole('heading', { level: 1, name: GREETING })).not.toBeInTheDocument()
  })

  it('replaces the landing history entry so Back is not a no-op', async () => {
    seedMode('advanced')
    authenticate(ADVANCED_OPERATOR_PERMISSIONS)

    const { router } = renderLanding()

    await screen.findByTestId(DASHBOARD_MARKER)
    await waitFor(() => expect(router.state.location.pathname).toBe('/app/dashboard'))

    await router.navigate(-1)

    await waitFor(() => expect(router.state.location.pathname).toBe('/before'))
    expect(await screen.findByText('before-landing')).toBeInTheDocument()
  })
})

describe('Critical alert at sign-in', () => {
  const SYSTEM_MARKER = 'system-route-marker'

  function serveCritical(count: number) {
    server.use(
      http.get('/api/alerts', ({ request }) => {
        const params = new URL(request.url).searchParams
        const attention = params.get('needsAttention') === 'true' && !params.has('box') && !params.has('boxId')
        return HttpResponse.json(alertPage(attention ? Array.from({ length: count }, () => wireAlert({ severity: 'Critical' })) : []))
      }),
    )
  }

  function DeepLinkLayout() {
    useDeepLinkConsumesCriticalLanding('/app')
    return <Outlet />
  }

  function renderWithSystemRoute(initialEntries = ['/app']) {
    const routes: RouteObject[] = [
      {
        path: '/app',
        element: <DeepLinkLayout />,
        children: [
          { index: true, element: <LandingRoute /> },
          { path: 'dashboard', element: <div data-testid={DASHBOARD_MARKER}>Dashboard</div> },
          { path: 'system', element: <div data-testid={SYSTEM_MARKER}>System</div> },
        ],
      },
    ]
    const router = createMemoryRouter(routes, { initialEntries })
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } })
    renderWithTheme(<QueryClientProvider client={client}><RouterProvider router={router} /></QueryClientProvider>)
    return router
  }

  it('sends an Advanced operator to System status when a Critical alert is open', async () => {
    seedMode('advanced')
    authenticate(ADVANCED_OPERATOR_PERMISSIONS)
    serveCritical(1)

    const router = renderWithSystemRoute()

    expect(await screen.findByTestId(SYSTEM_MARKER)).toBeInTheDocument()
    expect(router.state.location.pathname).toBe('/app/system')
  })

  it('lands on the dashboard when nothing is Critical', async () => {
    seedMode('advanced')
    authenticate(ADVANCED_OPERATOR_PERMISSIONS)
    serveCritical(0)

    renderWithSystemRoute()

    expect(await screen.findByTestId(DASHBOARD_MARKER)).toBeInTheDocument()
    expect(screen.queryByTestId(SYSTEM_MARKER)).not.toBeInTheDocument()
  })

  it('does it once per sign-in: the next landing goes to the dashboard', async () => {
    seedMode('advanced')
    authenticate(ADVANCED_OPERATOR_PERMISSIONS)
    serveCritical(1)

    renderWithSystemRoute()
    expect(await screen.findByTestId(SYSTEM_MARKER)).toBeInTheDocument()
    cleanup()

    renderWithSystemRoute()
    expect(await screen.findByTestId(DASHBOARD_MARKER)).toBeInTheDocument()
  })

  it('does it again at the next sign-in', async () => {
    seedMode('advanced')
    authenticate(ADVANCED_OPERATOR_PERMISSIONS)
    serveCritical(1)

    renderWithSystemRoute()
    expect(await screen.findByTestId(SYSTEM_MARKER)).toBeInTheDocument()
    cleanup()

    endSession()
    seedMode('advanced')
    authenticate(ADVANCED_OPERATOR_PERMISSIONS)
    renderWithSystemRoute()
    expect(await screen.findByTestId(SYSTEM_MARKER)).toBeInTheDocument()
  })

  it('skips a session that was entered through a deep link, whatever page it later lands on', async () => {
    seedMode('advanced')
    authenticate(ADVANCED_OPERATOR_PERMISSIONS)
    serveCritical(1)

    const router = renderWithSystemRoute(['/app/dashboard'])
    expect(await screen.findByTestId(DASHBOARD_MARKER)).toBeInTheDocument()
    await act(async () => { await router.navigate('/app') })

    await waitFor(() => expect(router.state.location.pathname).not.toBe('/app'))
    expect(router.state.location.pathname).toBe('/app/dashboard')
    expect(screen.queryByTestId(SYSTEM_MARKER)).not.toBeInTheDocument()
  })

  it('neither redirects nor asks about Critical alerts for an Advanced user who may not see System status', async () => {
    seedMode('advanced')
    authenticate(['utility.view'])
    const asked: string[] = []
    server.use(
      http.get('/api/alerts', ({ request }) => {
        asked.push(request.url)
        return HttpResponse.json(alertPage([wireAlert({ severity: 'Critical' })]))
      }),
    )

    renderWithSystemRoute()

    expect(await screen.findByTestId(DASHBOARD_MARKER)).toBeInTheDocument()
    expect(screen.queryByTestId(SYSTEM_MARKER)).not.toBeInTheDocument()
    expect(asked).toEqual([])
  })

  it('never redirects in Basic mode', async () => {
    seedMode('basic')
    authenticate(BASIC_RESIDENT_PERMISSIONS)
    serveCritical(1)

    renderWithSystemRoute()

    expect(await screen.findByRole('heading', { level: 1, name: GREETING })).toBeInTheDocument()
    expect(screen.queryByTestId(SYSTEM_MARKER)).not.toBeInTheDocument()
  })
})

describe('effective-mode clamp at the landing', () => {
  it('lands a non-qualifying user on Start even when the stored mode is advanced', async () => {
    seedMode('advanced')
    authenticate(BASIC_RESIDENT_PERMISSIONS)

    const { router } = renderLanding()

    expect(await screen.findByRole('heading', { level: 1, name: GREETING })).toBeInTheDocument()
    expect(router.state.location.pathname).toBe('/app')
    expect(screen.queryByTestId(DASHBOARD_MARKER)).not.toBeInTheDocument()
  })

  it('still lands a qualifying operator on the dashboard with the stored advanced mode', async () => {
    seedMode('advanced')
    authenticate(ADVANCED_OPERATOR_PERMISSIONS)

    const { router } = renderLanding()

    expect(await screen.findByTestId(DASHBOARD_MARKER)).toBeInTheDocument()
    await waitFor(() => expect(router.state.location.pathname).toBe('/app/dashboard'))
    expect(screen.queryByRole('heading', { level: 1, name: GREETING })).not.toBeInTheDocument()
  })
})

describe('unresolved session (no operator-facing Start flash)', () => {
  it('holds the landing behind RequireAuth and then goes straight to the dashboard, never mounting Start', async () => {
    seedMode('advanced')

    renderLandingUnderRequireAuth()

    expect(screen.getByText('Loading Reeve')).toBeInTheDocument()
    expect(screen.queryByTestId(DASHBOARD_MARKER)).not.toBeInTheDocument()
    expect(apiClient.devices.getTypedDevices).not.toHaveBeenCalled()

    act(() => {
      authenticate(ADVANCED_OPERATOR_PERMISSIONS)
    })

    expect(await screen.findByTestId(DASHBOARD_MARKER)).toBeInTheDocument()
    expect(apiClient.devices.getTypedDevices).not.toHaveBeenCalled()
    expect(screen.queryByRole('heading', { level: 1, name: GREETING })).not.toBeInTheDocument()
  })
})

describe('router wiring', () => {
  let appRoutes: RouteObject[]

  beforeAll(async () => {
    appRoutes = (await import('../../app/router')).appRoutes as RouteObject[]
  })

  it('guards the /app branch with RequireAuth, so the landing never renders on an unresolved session', () => {
    const appBranch = appRoutes.find((route) => route.path === '/app')
    expect(appBranch, '/app route missing from appRoutes').toBeDefined()

    expect((appBranch?.element as ReactElement).type).toBe(RequireAuth)
  })

  it('the /app index route renders LandingRoute, not an unconditional dashboard redirect', () => {
    const appBranch = appRoutes.find((route) => route.path === '/app')
    expect(appBranch, '/app route missing from appRoutes').toBeDefined()

    const layoutRoute = appBranch?.children?.[0]
    const indexRoute = layoutRoute?.children?.flatMap((route) => route.children ?? [route]).find((route) => route.index === true)
    expect(indexRoute, 'no index route under the AppLayout branch').toBeDefined()

    const element = indexRoute?.element as ReactElement
    expect(element.type).toBe(LandingRoute)
    expect(element.type).not.toBe(Navigate)
  })
})
