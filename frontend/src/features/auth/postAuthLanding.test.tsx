import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import {
  Navigate,
  RouterProvider,
  createMemoryRouter,
  type RouteObject,
} from 'react-router-dom'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import type { ReactElement } from 'react'

import { apiClient } from '../../lib/api'
import { buildUser } from '../../test/fixtures'
import { ChangePasswordPage } from './ChangePasswordPage'
import { LoginPage } from './LoginPage'
import { OidcCallbackPage } from './OidcCallbackPage'
import { PendingPasswordChangeRoute, PublicOnlyRoute } from './RequireAuth'
import { POST_AUTH_LANDING_PATH } from './postAuthLanding'
import { resetAuthStore, useAuthStore } from './authStore'

const LANDING_MARKER = 'post-auth-landing-marker'
const DASHBOARD_MARKER = 'post-auth-dashboard-marker'

const landingRoutes: RouteObject[] = [
  { path: '/app', element: <div data-testid={LANDING_MARKER}>landing</div> },
  { path: '/app/dashboard', element: <div data-testid={DASHBOARD_MARKER}>dashboard</div> },
]

function renderAt(path: string, routes: RouteObject[]) {
  const router = createMemoryRouter([...routes, ...landingRoutes], { initialEntries: [path] })
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  })
  const result = render(
    <QueryClientProvider client={client}>
      <RouterProvider router={router} />
    </QueryClientProvider>,
  )
  return { ...result, router }
}

async function expectLandedOnDispatcher(router: ReturnType<typeof renderAt>['router']) {
  expect(await screen.findByTestId(LANDING_MARKER)).toBeInTheDocument()
  await waitFor(() => expect(router.state.location.pathname).toBe(POST_AUTH_LANDING_PATH))
  expect(screen.queryByTestId(DASHBOARD_MARKER)).not.toBeInTheDocument()
}

const LOGIN_OPTIONS = { localLoginEnabled: true, oidcProviders: [] }

beforeEach(() => {
  resetAuthStore()
  vi.spyOn(apiClient.auth, 'getLoginOptions').mockResolvedValue(LOGIN_OPTIONS as never)
})

afterEach(() => {
  cleanup()
  resetAuthStore()
})

describe('the landing target is a single named constant', () => {
  it('is /app — the dispatcher — and not one of the destinations it dispatches to', () => {
    expect(POST_AUTH_LANDING_PATH).toBe('/app')
    expect(POST_AUTH_LANDING_PATH).not.toBe('/app/dashboard')
  })
})

describe('LoginPage success paths', () => {
  it('lands on the dispatcher after a password sign-in', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.auth, 'login').mockResolvedValue({ user: buildUser() } as never)

    const { router } = renderAt('/login', [{ path: '/login', element: <LoginPage /> }])

    await user.type(await screen.findByLabelText(/user name/i), 'resident')
    await user.type(screen.getByLabelText(/password/i), 'secret')
    await user.click(screen.getByRole('button', { name: /^sign in$/i }))

    await expectLandedOnDispatcher(router)
    expect(useAuthStore.getState().status).toBe('authenticated')
  })

  it('lands on the dispatcher after a TOTP second factor', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.auth, 'login').mockResolvedValue({
      requires2Fa: true,
      challengeToken: 'challenge-token',
      availableMethods: ['totp'],
    } as never)
    vi.spyOn(apiClient.auth, 'verify2fa').mockResolvedValue({ user: buildUser() } as never)

    const { router } = renderAt('/login', [{ path: '/login', element: <LoginPage /> }])

    await user.type(await screen.findByLabelText(/user name/i), 'resident')
    await user.type(screen.getByLabelText(/password/i), 'secret')
    await user.click(screen.getByRole('button', { name: /^sign in$/i }))

    await user.type(await screen.findByLabelText(/authenticator code/i), '123456')
    await user.click(screen.getByRole('button', { name: /^verify$/i }))

    await expectLandedOnDispatcher(router)
  })
})

describe('OidcCallbackPage', () => {
  it('lands on the dispatcher after a federated sign-in', async () => {
    vi.spyOn(apiClient.auth, 'handleOidcCallback').mockResolvedValue({ user: buildUser() } as never)

    const { router } = renderAt('/oidc/callback?code=demo&state=demo', [
      { path: '/oidc/callback', element: <OidcCallbackPage /> },
    ])

    await expectLandedOnDispatcher(router)
  })
})

describe('ChangePasswordPage', () => {
  it('lands on the dispatcher after the forced rotation completes', async () => {
    const user = setupUser()
    vi.spyOn(apiClient.auth, 'changeBootstrapPassword').mockResolvedValue(buildUser() as never)

    const { router } = renderAt('/change-password', [
      { path: '/change-password', element: <ChangePasswordPage /> },
    ])

    await user.type(await screen.findByLabelText(/current password/i), 'bootstrap')
    await user.type(screen.getByLabelText(/^new password/i), 'NewSecurePassword!1')
    await user.type(screen.getByLabelText(/confirm new password/i), 'NewSecurePassword!1')
    await user.click(screen.getByRole('button', { name: /change password and continue/i }))

    await expectLandedOnDispatcher(router)
  })
})

describe('already-authenticated guard bounces', () => {
  it('sends an authenticated user away from /login to the dispatcher', async () => {
    useAuthStore.getState().setAuthenticated(buildUser())

    const { router } = renderAt('/login', [
      {
        element: <PublicOnlyRoute />,
        children: [{ path: '/login', element: <div>login-form</div> }],
      },
    ])

    await expectLandedOnDispatcher(router)
    expect(screen.queryByText('login-form')).not.toBeInTheDocument()
  })

  it('sends an authenticated user away from /change-password to the dispatcher', async () => {
    useAuthStore.getState().setAuthenticated(buildUser())

    const { router } = renderAt('/change-password', [
      {
        element: <PendingPasswordChangeRoute />,
        children: [{ path: '/change-password', element: <div>change-password-form</div> }],
      },
    ])

    await expectLandedOnDispatcher(router)
    expect(screen.queryByText('change-password-form')).not.toBeInTheDocument()
  })
})

describe('the site root', () => {
  let appRoutes: RouteObject[]

  beforeAll(async () => {
    appRoutes = (await import('../../app/router')).appRoutes as RouteObject[]
  })

  it('redirects / to the dispatcher, not straight to the dashboard', () => {
    const rootRoute = appRoutes.find((route) => route.path === '/')
    expect(rootRoute, 'no "/" route in appRoutes').toBeDefined()

    const element = rootRoute?.element as ReactElement<{ to: string; replace?: boolean }>
    expect(element.type).toBe(Navigate)
    expect(element.props.to).toBe(POST_AUTH_LANDING_PATH)
    expect(element.props.replace).toBe(true)
  })
})

