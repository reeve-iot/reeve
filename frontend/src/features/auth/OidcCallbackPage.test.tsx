import { cleanup, screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { buildUser } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { useAuthStore } from './authStore'
import { clearBindingVerifier } from './challengeBinding'
import { clearProviderRoundTrip, rememberProviderHandoff } from './stepUpProviderRoundTrip'

beforeAll(async () => {
  server.use(http.get('/api/auth/oidc/callback', () => HttpResponse.json(twoFactorCallbackBody)))
  await warmUpRoute(
    { path: CALLBACK_PATH, status: 'anonymous', user: null },
    (wait) => screen.findByText(/choose how to verify your identity/i, {}, wait),
  )
})

beforeEach(() => {
  clearBindingVerifier()
  clearProviderRoundTrip()
})
afterEach(() => vi.useRealTimers())

const CALLBACK_PATH = '/oidc/callback?code=demo-code&state=oidc-state'
const CHALLENGE_TOKEN = 'oidc-challenge-token-abc123'

const twoFactorCallbackBody = {
  requiresPasswordChange: false,
  requires2Fa: true,
  challengeToken: CHALLENGE_TOKEN,
  user: null,
  availableMethods: ['totp', 'backup_code'],
}

describe('OidcCallbackPage — a callback that requires a second factor', () => {
  it('shows an expired step-up return instead of treating it as an OIDC sign-in', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-10-07T12:00:00Z'))
    rememberProviderHandoff({ state: 'oidc-state', bindingVerifier: 'bound-verifier', purpose: 'disable_2fa', returnTo: '/app/settings/security' })
    vi.setSystemTime(new Date('2026-10-07T12:16:00Z'))
    let callbackRequests = 0
    server.use(http.post('/api/users/me/step-up/provider/callback', () => {
      callbackRequests += 1
      return HttpResponse.json({ stepUpToken: 'unused', expiresAt: '2099-01-01T00:05:00Z' })
    }))

    await renderApp({ path: CALLBACK_PATH, status: 'authenticated', user: buildUser() })

    expect(await screen.findByText(/that confirmation did not complete/i)).toBeInTheDocument()
    expect(screen.queryByText(/oidc sign-in failed/i)).not.toBeInTheDocument()
    expect(callbackRequests).toBe(0)
  })

  it.each([
    ['/backup-codes-low', 'regenerate_backup_codes', /confirmation is ready/i],
    ['/app/settings/security', 'disable_2fa', /disable two-factor authentication/i],
  ] as const)('resumes the %s origin with the matching purpose proof', async (returnTo, purpose, readyText) => {
    rememberProviderHandoff({ state: 'oidc-state', bindingVerifier: 'bound-verifier', purpose, returnTo })
    server.use(http.post('/api/users/me/step-up/provider/callback', () =>
      HttpResponse.json({ stepUpToken: 'returned-proof', expiresAt: '2099-01-01T00:05:00Z' }),
    ))

    const { router } = await renderApp({ path: CALLBACK_PATH, status: 'authenticated', user: buildUser() })

    expect(await screen.findByText(readyText)).toBeInTheDocument()
    expect(router.state.location.pathname).toBe(returnTo)
    expect(window.sessionStorage.getItem('reeve.stepup.proof')).toBeNull()
  })

  it.each([
    '/app/admin/integrations/secrets?tab=stored',
  ])('returns a provider proof to the originating secret reveal from %s', async (returnTo) => {
    const user = setupUser()
    const location = { kind: 'plugin' as const, instanceId: '11111111-1111-4111-8111-111111111111', fieldName: 'apiToken' }
    rememberProviderHandoff({ state: 'oidc-state', bindingVerifier: 'bound-verifier', purpose: 'reveal_secret', returnTo, resumeContext: location })
    let revealed = false
    server.use(
      http.post('/api/users/me/step-up/provider/callback', async ({ request }) => {
        expect(await request.json()).toEqual({ state: 'oidc-state', code: 'demo-code', bindingVerifier: 'bound-verifier' })
        return HttpResponse.json({ stepUpToken: 'returned-proof', expiresAt: '2099-01-01T00:05:00Z' })
      }),
      http.get('/api/secrets/stored-values', () => HttpResponse.json([{
        location, instanceName: 'Kitchen bridge', ownerName: 'Acme connector', pluginTypeId: 'acme.connector', status: 'stored_value',
      }])),
      http.get('/api/secrets/providers', () => HttpResponse.json({ providers: [], requireReferences: false })),
      http.get('/api/secrets/policy', () => HttpResponse.json({ requireReferences: false })),
      http.post('/api/secrets/stored-values/reveal', async ({ request }) => {
        expect(await request.json()).toEqual({ location, stepUpToken: 'returned-proof' })
        revealed = true
        return HttpResponse.json({ value: 'shown-only-after-click' })
      }),
    )

    const { router } = await renderApp({ path: CALLBACK_PATH, status: 'authenticated', user: buildUser(['secrets.bind']) })

    expect(await screen.findByRole('button', { name: /reveal now/i })).toBeInTheDocument()
    expect(router.state.location.pathname).toBe('/app/admin/integrations/secrets')
    expect(router.state.location.search).toBe('?tab=stored')
    expect(revealed).toBe(false)
    await user.click(screen.getByRole('button', { name: /reveal now/i }))
    expect(await screen.findByDisplayValue('shown-only-after-click')).toBeInTheDocument()
    expect(revealed).toBe(true)
    expect(window.sessionStorage.getItem('reeve.stepup.proof')).toBeNull()
  })

  it('renders the 2FA step instead of an error', async () => {
    server.use(http.get('/api/auth/oidc/callback', () => HttpResponse.json(twoFactorCallbackBody)))

    await renderApp({ path: CALLBACK_PATH, status: 'anonymous', user: null })

    expect(await screen.findByText(/choose how to verify your identity/i)).toBeInTheDocument()

    expect(screen.queryByText(/oidc sign-in failed/i)).not.toBeInTheDocument()
  })

  it('falls back to the authenticator form when the callback names no methods', async () => {
    server.use(
      http.get('/api/auth/oidc/callback', () =>
        HttpResponse.json({ ...twoFactorCallbackBody, availableMethods: null }),
      ),
    )

    await renderApp({ path: CALLBACK_PATH, status: 'anonymous', user: null })

    expect(await screen.findByLabelText(/authenticator code/i)).toBeInTheDocument()
    expect(screen.queryByText(/choose how to verify your identity/i)).not.toBeInTheDocument()
  })

  it('establishes no session while the challenge is unanswered', async () => {
    server.use(http.get('/api/auth/oidc/callback', () => HttpResponse.json(twoFactorCallbackBody)))

    await renderApp({ path: CALLBACK_PATH, status: 'anonymous', user: null })
    await screen.findByText(/choose how to verify your identity/i)

    expect(useAuthStore.getState().status).toBe('anonymous')
    expect(useAuthStore.getState().user).toBeNull()
  })

  it('completes with a TOTP code and lands on the dispatcher', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/auth/oidc/callback', () => HttpResponse.json(twoFactorCallbackBody)),
      http.post('/api/auth/2fa/verify', () =>
        HttpResponse.json({ requiresPasswordChange: false, requires2Fa: false, challengeToken: null, user: buildUser() }),
      ),
    )

    await renderApp({ path: CALLBACK_PATH, status: 'anonymous', user: null })

    await user.click(await screen.findByRole('radio', { name: /use authenticator app code/i }))
    await user.click(screen.getByRole('button', { name: /^continue$/i }))
    await user.type(await screen.findByLabelText(/authenticator code/i), '123456')
    await user.click(screen.getByRole('button', { name: /^verify$/i }))

    expect(await screen.findByRole('heading', { level: 1, name: /^Good (morning|afternoon|evening|night)$/ })).toBeInTheDocument()
    expect(useAuthStore.getState().status).toBe('authenticated')
  })

  it('completes with a backup code and lands on the dispatcher', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/auth/oidc/callback', () => HttpResponse.json(twoFactorCallbackBody)),
      http.post('/api/auth/2fa/verify', () =>
        HttpResponse.json({ requiresPasswordChange: false, requires2Fa: false, challengeToken: null, user: buildUser() }),
      ),
    )

    await renderApp({ path: CALLBACK_PATH, status: 'anonymous', user: null })

    await user.click(await screen.findByRole('radio', { name: /use a backup code/i }))
    await user.click(screen.getByRole('button', { name: /^continue$/i }))
    await user.type(await screen.findByLabelText(/backup code/i), 'ABCDE-FGHIJ')
    await user.click(screen.getByRole('button', { name: /^verify$/i }))

    expect(await screen.findByRole('heading', { level: 1, name: /^Good (morning|afternoon|evening|night)$/ })).toBeInTheDocument()
    expect(useAuthStore.getState().status).toBe('authenticated')
  })

  it('reaches the security-key assertion when WebAuthn is the only enrolled method', async () => {
    let beginAssertionRequests = 0
    server.use(
      http.get('/api/auth/oidc/callback', () =>
        HttpResponse.json({ ...twoFactorCallbackBody, availableMethods: ['webauthn'] }),
      ),
      http.post('/api/auth/2fa/webauthn/begin-assertion', () => {
        beginAssertionRequests += 1
        return new Promise(() => {})
      }),
    )

    await renderApp({ path: CALLBACK_PATH, status: 'anonymous', user: null })

    expect(await screen.findByText(/use your security key to sign in/i)).toBeInTheDocument()
    expect(screen.queryByText(/choose how to verify your identity/i)).not.toBeInTheDocument()
    await waitFor(() => expect(beginAssertionRequests).toBe(1))
  })

  it('leaves the challenge usable after a rejected code', async () => {
    const user = setupUser()
    server.use(http.get('/api/auth/oidc/callback', () => HttpResponse.json(twoFactorCallbackBody)))

    await renderApp({ path: CALLBACK_PATH, status: 'anonymous', user: null })

    await user.click(await screen.findByRole('radio', { name: /use authenticator app code/i }))
    await user.click(screen.getByRole('button', { name: /^continue$/i }))
    await user.type(await screen.findByLabelText(/authenticator code/i), '000000')
    await user.click(screen.getByRole('button', { name: /^verify$/i }))

    expect(await screen.findByText(/invalid code\. please try again\./i)).toBeInTheDocument()
    expect(await screen.findByLabelText(/authenticator code/i)).toBeEnabled()
    expect(useAuthStore.getState().status).toBe('anonymous')
  })

  it('returns to the login screen when the user backs out', async () => {
    const user = setupUser()
    server.use(http.get('/api/auth/oidc/callback', () => HttpResponse.json(twoFactorCallbackBody)))

    await renderApp({ path: CALLBACK_PATH, status: 'anonymous', user: null })

    await user.click(await screen.findByRole('button', { name: /^back$/i }))

    expect(await screen.findByRole('button', { name: /^sign in$/i })).toBeInTheDocument()
  })
})

describe('OidcCallbackPage — a callback that fails', () => {
  it('offers a way out of a failed callback', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/auth/oidc/callback', () =>
        HttpResponse.json({ status: 400, detail: 'binding_verifier_required' }, { status: 400 }),
      ),
    )

    await renderApp({ path: '/oidc/callback?code=x&state=y', status: 'anonymous', user: null })

    const restart = await screen.findByRole('button', { name: /back to sign-in/i })
    await user.click(restart)

    expect(await screen.findByRole('button', { name: /^sign in$/i })).toBeInTheDocument()
  })
})

describe('OidcCallbackPage — a callback that belongs to the Android app', () => {
  const NATIVE_REDIRECT_URI = 'dev.reeve-iot.mobile://auth-callback?handoff=handoff-token-xyz'

  it('navigates the browser to the app URI instead of rendering a failure', async () => {
    const originalLocation = window.location
    const assignSpy = vi.fn()
    Object.defineProperty(window, 'location', {
      configurable: true,
      value: { ...originalLocation, assign: assignSpy },
    })

    try {
      server.use(
        http.get('/api/auth/oidc/callback', () =>
          HttpResponse.json({ nativeRedirectUri: NATIVE_REDIRECT_URI }),
        ),
      )

      await renderApp({ path: CALLBACK_PATH, status: 'anonymous', user: null })

      await waitFor(() => expect(assignSpy).toHaveBeenCalledWith(NATIVE_REDIRECT_URI))

      expect(screen.queryByText(/oidc sign-in failed/i)).not.toBeInTheDocument()
    } finally {
      Object.defineProperty(window, 'location', { configurable: true, value: originalLocation })
    }
  })

  it('signs no one in in the browser and leaves a legible tab behind', async () => {
    const originalLocation = window.location
    Object.defineProperty(window, 'location', {
      configurable: true,
      value: { ...originalLocation, assign: vi.fn() },
    })

    try {
      server.use(
        http.get('/api/auth/oidc/callback', () =>
          HttpResponse.json({ nativeRedirectUri: NATIVE_REDIRECT_URI }),
        ),
      )

      await renderApp({ path: CALLBACK_PATH, status: 'anonymous', user: null })

      expect(await screen.findByText(/returning to the reeve app/i)).toBeInTheDocument()
      expect(useAuthStore.getState().status).toBe('anonymous')
      expect(useAuthStore.getState().user).toBeNull()
      expect(screen.queryByText(/oidc sign-in failed/i)).not.toBeInTheDocument()
    } finally {
      Object.defineProperty(window, 'location', { configurable: true, value: originalLocation })
    }
  })

})

describe('OidcCallbackPage — the single-use authorization code', () => {
  const OTHER_USER = {
    ...buildUser(),
    id: '11111111-1111-4111-8111-111111111111',
    userName: 'someone-else',
  }

  function countingCallbackHandler(body: unknown) {
    const state = { calls: 0 }
    server.use(
      http.get('/api/auth/oidc/callback', () => {
        state.calls += 1
        return HttpResponse.json(body)
      }),
    )
    return state
  }

  it('is spent once when the callback signs in a DIFFERENT principal than the tab already held', async () => {
    const calls = countingCallbackHandler({
      user: buildUser(),
      userLinked: true,
      userCreated: false,
    })

    await renderApp({ path: CALLBACK_PATH, status: 'authenticated', user: OTHER_USER })

    expect(await screen.findByRole('heading', { level: 1, name: /^Good (morning|afternoon|evening|night)$/ })).toBeInTheDocument()

    await waitFor(() => expect(useAuthStore.getState().status).toBe('authenticated'))
    expect(calls.calls).toBe(1)
  })

  it('CONTROL — the harness can observe a second request', async () => {
    const calls = countingCallbackHandler({ user: buildUser(), userLinked: true, userCreated: false })

    await renderApp({ path: CALLBACK_PATH, status: 'anonymous', user: null })
    await screen.findByRole('heading', { level: 1, name: /^Good (morning|afternoon|evening|night)$/ })
    expect(calls.calls).toBe(1)

    cleanup()
    await renderApp({ path: '/oidc/callback?code=demo-code-2&state=oidc-state', status: 'anonymous', user: null })
    await screen.findByRole('heading', { level: 1, name: /^Good (morning|afternoon|evening|night)$/ })

    expect(calls.calls).toBe(2)
  })
})

describe('OidcCallbackPage — a callback that issues a session', () => {
  it('signs the user in directly when no second factor is enrolled', async () => {
    await renderApp({ path: CALLBACK_PATH, status: 'anonymous', user: null })

    expect(await screen.findByRole('heading', { level: 1, name: /^Good (morning|afternoon|evening|night)$/ })).toBeInTheDocument()
    expect(useAuthStore.getState().status).toBe('authenticated')
    expect(screen.queryByText(/two-factor authentication/i)).not.toBeInTheDocument()
  })
})
