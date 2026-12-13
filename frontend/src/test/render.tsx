import { QueryClientProvider } from '@tanstack/react-query'
import { cleanup, render as rtlRender, waitFor, type RenderOptions } from '@testing-library/react'
import { createMemoryRouter, RouterProvider, MemoryRouter } from 'react-router-dom'
import type { CurrentUser } from '../contracts/generated/identity'
import { LAZY_ROUTE_LOADING_TESTID } from '../app/lazyRouteLoading'
import { queryClient } from '../lib/queryClient'
import { AppThemeProvider } from '../lib/theme-provider'
import { useAuthStore } from '../features/auth/authStore'
import { CriticalConfirmationHost } from '../features/devices/critical/CriticalConfirmationHost'
import { buildUser } from './fixtures'
import { trackRouter } from './disposableRouters'

let _appRoutes: typeof import('../app/router')['appRoutes'] | null = null

async function getAppRoutes() {
  if (!_appRoutes) {
    const mod = await import('../app/router')
    _appRoutes = mod.appRoutes
  }
  return _appRoutes
}

const LAZY_ROUTE_LOADING_SELECTOR = `[data-testid="${LAZY_ROUTE_LOADING_TESTID}"]`

async function waitForLazyRouteChunk(container: HTMLElement) {
  if (!container.querySelector(LAZY_ROUTE_LOADING_SELECTOR)) {
    return
  }

  await waitFor(
    () => {
      if (container.querySelector(LAZY_ROUTE_LOADING_SELECTOR)) {
        throw new Error('Timed out waiting for the lazy route chunk to finish loading.')
      }
    },
    { timeout: 20_000 },
  )
}

export function render(ui: React.ReactElement) {
  return rtlRender(
    <AppThemeProvider>
      <QueryClientProvider client={queryClient}>
        <MemoryRouter>{ui}</MemoryRouter>
        <CriticalConfirmationHost />
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

export function renderWithTheme(ui: React.ReactElement, options?: Omit<RenderOptions, 'queries'>) {
  return rtlRender(ui, { ...options, wrapper: AppThemeProvider })
}

export function renderWithDataRouter(ui: React.ReactElement, { path = '/' }: { path?: string } = {}) {
  const router = trackRouter(createMemoryRouter([{ path: '*', element: ui }], {
    initialEntries: [path],
  }))
  return rtlRender(
    <AppThemeProvider>
      <QueryClientProvider client={queryClient}>
        <RouterProvider router={router} />
        <CriticalConfirmationHost />
      </QueryClientProvider>
    </AppThemeProvider>,
  )
}

export interface RenderAppOptions {
  path?: string
  user?: CurrentUser | null
  status?: 'anonymous' | 'pending-password-change' | 'authenticated'
}

export async function renderApp(options: RenderAppOptions = {}) {
  const {
    path = '/app/dashboard',
    user = buildUser(),
    status = 'authenticated',
  } = options

  useAuthStore.setState({
    user: status === 'authenticated' ? user : null,
    status,
  })

  const appRoutes = await getAppRoutes()
  const router = trackRouter(createMemoryRouter(appRoutes, {
    initialEntries: [path],
  }))

  const result = rtlRender(
    <AppThemeProvider>
      <QueryClientProvider client={queryClient}>
        <RouterProvider router={router} />
        <CriticalConfirmationHost />
      </QueryClientProvider>
    </AppThemeProvider>,
  )

  await waitForLazyRouteChunk(result.container)

  return { router, ...result }
}

const WARM_UP_WAIT = { timeout: 240_000 } as const

export async function warmUpRoute(
  options: RenderAppOptions,
  ready: (wait: typeof WARM_UP_WAIT) => Promise<unknown>,
) {
  await renderApp(options)
  await ready(WARM_UP_WAIT)
  cleanup()
}
