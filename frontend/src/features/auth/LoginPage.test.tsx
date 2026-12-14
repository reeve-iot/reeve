import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'

beforeAll(async () => {
  server.use(
    http.get('/api/auth/login-options', () =>
      HttpResponse.json({
        localLoginEnabled: true,
        oidcProviders: [{ id: '00000000-0000-0000-0000-0000000000aa', name: 'Authentik' }],
      }),
    ),
  )
  await warmUpRoute(
    { path: '/login', status: 'anonymous' },
    (wait) => screen.findByRole('button', { name: 'Authentik' }, wait),
  )
})

const CHALLENGE_TOKEN = 'test-challenge-token-abc123'

function createMemoryStorage(): Storage {
  const map = new Map<string, string>()
  return {
    get length() {
      return map.size
    },
    clear: () => map.clear(),
    getItem: (key: string) => (map.has(key) ? (map.get(key) as string) : null),
    key: (index: number) => Array.from(map.keys())[index] ?? null,
    removeItem: (key: string) => {
      map.delete(key)
    },
    setItem: (key: string, value: string) => {
      map.set(key, value)
    },
  }
}

afterEach(() => {
  vi.unstubAllGlobals()
})

const NOT_CONFIGURED_COPY = /no oidc providers configured|enable external sign-in/i

const mockUserResponse = {
  requiresPasswordChange: false,
  requires2Fa: false,
  challengeToken: null,
  user: {
    id: '00000000-0000-0000-0000-000000000001',
    userName: 'testuser',
    displayName: 'Test User',
    email: 'test@example.com',
    mustChangePassword: false,
    roles: ['Household Member'],
    permissions: ['rooms.view'],
  },
}

describe('login page', () => {
  it('renders the oidc section only when a provider is actually configured', async () => {
    server.use(
      http.get('/api/auth/login-options', () =>
        HttpResponse.json({
          localLoginEnabled: true,
          oidcProviders: [{ id: '00000000-0000-0000-0000-0000000000aa', name: 'Authentik' }],
        }),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    expect(await screen.findByRole('button', { name: 'Authentik' })).toBeInTheDocument()
    expect(screen.getByText(/or sign in with/i)).toBeInTheDocument()
    expect(screen.queryByText(NOT_CONFIGURED_COPY)).not.toBeInTheDocument()
  })

  it('offers no "not configured" alert when NOTHING is configured', async () => {
    server.use(
      http.get('/api/auth/login-options', () =>
        HttpResponse.json({ localLoginEnabled: false, oidcProviders: [] }),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    await waitFor(() =>
      expect(screen.queryByRole('button', { name: /^sign in$/i })).not.toBeInTheDocument(),
    )
    expect(screen.queryByText(NOT_CONFIGURED_COPY)).not.toBeInTheDocument()
  })

  it('starts with an empty user name, so no account name reads as a default credential', async () => {
    await renderApp({ path: '/login', status: 'anonymous' })

    expect(await screen.findByLabelText(/user name/i)).toHaveValue('')
  })

  it('shows a local sign-in error when bootstrap login fails', async () => {
    const user = setupUser()
    server.use(
      http.post('/api/auth/login', () =>
        HttpResponse.json({ title: 'Unauthorized', detail: 'Bootstrap password is invalid.', status: 401 }, { status: 401 }),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    await user.clear(await screen.findByLabelText(/password/i))
    await user.type(screen.getByLabelText(/password/i), 'wrong-password')
    await user.click(screen.getByRole('button', { name: /^sign in$/i }))

    expect(await screen.findByText(/sign-in failed/i)).toBeInTheDocument()
    expect(screen.getByText(/bootstrap password is invalid\./i)).toBeInTheDocument()
  })

  it('tells a blocked address why sign-in is refused', async () => {
    const user = setupUser()
    server.use(
      http.post('/api/auth/login', () =>
        HttpResponse.json(
          {
            title: 'Too Many Requests',
            detail: 'Too many failed sign-in attempts from this address. Try again later.',
            status: 429,
          },
          { status: 429, headers: { 'Retry-After': '900' } },
        ),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    await user.type(await screen.findByLabelText(/password/i), 'any-password')
    await user.click(screen.getByRole('button', { name: /^sign in$/i }))

    expect(await screen.findByText(/sign-in failed/i)).toBeInTheDocument()
    expect(screen.getByText(/too many failed sign-in attempts from this address/i)).toBeInTheDocument()
  })

  it('starts oidc sign-in and redirects the browser to the provider authorization url', async () => {
    const user = setupUser()
    const originalLocation = window.location
    const assignSpy = vi.fn()

    Object.defineProperty(window, 'location', {
      configurable: true,
      value: {
        ...originalLocation,
        assign: assignSpy,
      },
    })

    await renderApp({ path: '/login', status: 'anonymous' })

    await user.click(await screen.findByRole('button', { name: /authentik/i }))

    expect(assignSpy).toHaveBeenCalledWith('https://auth.local/application/o/authorize/?client_id=reeve-web')

    Object.defineProperty(window, 'location', {
      configurable: true,
      value: originalLocation,
    })
  })

  it('shows the oidc challenge error when challenge creation fails', async () => {
    const user = setupUser()
    server.use(
      http.post('/api/auth/oidc/challenge', () =>
        HttpResponse.json({ title: 'Bad Gateway', detail: 'OIDC broker is unavailable.', status: 502 }, { status: 502 }),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    await user.click(await screen.findByRole('button', { name: /authentik/i }))

    expect(await screen.findByText(/could not start sign-in with that provider/i)).toBeInTheDocument()
    expect(screen.getByText(/oidc broker is unavailable\./i)).toBeInTheDocument()
  })

  it('hides local login form and divider when local login is disabled', async () => {
    server.use(
      http.get('/api/auth/login-options', () =>
        HttpResponse.json({
          localLoginEnabled: false,
          oidcProviders: [
            {
              id: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee',
              name: 'Authentik',
              issuer: 'https://auth.local',
              authorizationEndpoint: 'https://auth.local/auth',
              scope: 'openid'
            }
          ]
        })
      )
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    expect(await screen.findByRole('button', { name: /authentik/i })).toBeInTheDocument()
    expect(screen.queryByLabelText(/user name/i)).not.toBeInTheDocument()
    expect(screen.queryByLabelText(/password/i)).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^sign in$/i })).not.toBeInTheDocument()
    expect(screen.queryByText(/or sign in with/i)).not.toBeInTheDocument()
  })

  describe('2FA challenge flow', () => {
    it('shows the TOTP verification screen after login returns requires2Fa=true', async () => {
      const user = setupUser()
      server.use(
        http.post('/api/auth/login', () =>
          HttpResponse.json({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: CHALLENGE_TOKEN,
            user: null,
          }),
        ),
      )

      await renderApp({ path: '/login', status: 'anonymous' })

      await user.type(await screen.findByLabelText(/password/i), 'mypassword')
      await user.click(screen.getByRole('button', { name: /^sign in$/i }))

      expect(await screen.findByText(/two-factor authentication/i)).toBeInTheDocument()
      expect(screen.getByText(/enter the 6-digit code from your authenticator app/i)).toBeInTheDocument()
      expect(screen.getByLabelText(/authenticator code/i)).toBeInTheDocument()
    })

    it('mints a binding verifier before login and presents the SAME one at verify', async () => {
      const user = setupUser()
      const storage = createMemoryStorage()
      vi.stubGlobal('localStorage', storage)
      let loginBody: Record<string, unknown> | null = null
      let verifyBody: Record<string, unknown> | null = null
      server.use(
        http.post('/api/auth/login', async ({ request }) => {
          loginBody = (await request.json()) as Record<string, unknown>
          return HttpResponse.json({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: CHALLENGE_TOKEN,
            user: null,
          })
        }),
        http.post('/api/auth/2fa/verify', async ({ request }) => {
          verifyBody = (await request.json()) as Record<string, unknown>
          return HttpResponse.json(mockUserResponse)
        }),
      )

      await renderApp({ path: '/login', status: 'anonymous' })

      await user.type(await screen.findByLabelText(/password/i), 'mypassword')
      await user.click(screen.getByRole('button', { name: /^sign in$/i }))

      await user.type(await screen.findByLabelText(/authenticator code/i), '123456')
      await user.click(screen.getByRole('button', { name: /^verify$/i }))

      await screen.findByRole('heading', { level: 1, name: /^Good (morning|afternoon|evening|night)$/ })

      expect(loginBody).not.toBeNull()
      expect(loginBody!.bindingVerifier).toMatch(/^[A-Za-z0-9_-]{43}$/)
      expect(verifyBody).not.toBeNull()
      expect(verifyBody!.bindingVerifier).toBe(loginBody!.bindingVerifier)
      expect(storage.getItem('reeve.2fa.binding')).toBeNull()
    })

    it('Verify button is disabled until 6 digits are entered', async () => {
      const user = setupUser()
      server.use(
        http.post('/api/auth/login', () =>
          HttpResponse.json({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: CHALLENGE_TOKEN,
            user: null,
          }),
        ),
      )

      await renderApp({ path: '/login', status: 'anonymous' })

      await user.type(await screen.findByLabelText(/password/i), 'mypassword')
      await user.click(screen.getByRole('button', { name: /^sign in$/i }))

      const verifyButton = await screen.findByRole('button', { name: /verify/i })
      expect(verifyButton).toBeDisabled()

      await user.type(screen.getByLabelText(/authenticator code/i), '12345')
      expect(verifyButton).toBeDisabled()

      await user.type(screen.getByLabelText(/authenticator code/i), '6')
      expect(verifyButton).not.toBeDisabled()
    })

    it('successful TOTP verification navigates to the post-auth landing', async () => {
      const user = setupUser()
      server.use(
        http.post('/api/auth/login', () =>
          HttpResponse.json({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: CHALLENGE_TOKEN,
            user: null,
          }),
        ),
        http.post('/api/auth/2fa/verify', () => HttpResponse.json(mockUserResponse)),
      )

      await renderApp({ path: '/login', status: 'anonymous' })

      await user.type(await screen.findByLabelText(/password/i), 'mypassword')
      await user.click(screen.getByRole('button', { name: /^sign in$/i }))

      await user.type(await screen.findByLabelText(/authenticator code/i), '123456')
      await user.click(screen.getByRole('button', { name: /verify/i }))

      expect(await screen.findByRole('heading', { level: 1, name: /^Good (morning|afternoon|evening|night)$/ })).toBeInTheDocument()
    })

    it('shows error when TOTP code is invalid', async () => {
      const user = setupUser()
      server.use(
        http.post('/api/auth/login', () =>
          HttpResponse.json({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: CHALLENGE_TOKEN,
            user: null,
          }),
        ),
        http.post('/api/auth/2fa/verify', () =>
          HttpResponse.json(
            { title: 'Invalid code', detail: 'totp_wrong_code', status: 401 },
            { status: 401 },
          ),
        ),
      )

      await renderApp({ path: '/login', status: 'anonymous' })

      await user.type(await screen.findByLabelText(/password/i), 'mypassword')
      await user.click(screen.getByRole('button', { name: /^sign in$/i }))

      await user.type(await screen.findByLabelText(/authenticator code/i), '999999')
      await user.click(screen.getByRole('button', { name: /verify/i }))

      expect(await screen.findByText(/invalid code/i)).toBeInTheDocument()
    })

    it('keeps the user on the 2FA screen with a visible error after rate-limit, with input and verify disabled', async () => {
      const user = setupUser()
      server.use(
        http.post('/api/auth/login', () =>
          HttpResponse.json({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: CHALLENGE_TOKEN,
            user: null,
          }),
        ),
        http.post('/api/auth/2fa/verify', () =>
          HttpResponse.json(
            { title: 'Rate limited', detail: 'rate_limited: too many attempts', status: 429 },
            { status: 429 },
          ),
        ),
      )

      await renderApp({ path: '/login', status: 'anonymous' })

      await user.type(await screen.findByLabelText(/password/i), 'mypassword')
      await user.click(screen.getByRole('button', { name: /^sign in$/i }))

      await user.type(await screen.findByLabelText(/authenticator code/i), '111111')
      await user.click(screen.getByRole('button', { name: /verify/i }))

      expect(await screen.findByText(/too many failed attempts/i)).toBeInTheDocument()
      const totpInput = screen.getByLabelText(/authenticator code/i)
      expect(totpInput).toBeDisabled()
      expect(screen.getByRole('button', { name: /verify/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /back to login/i })).toBeInTheDocument()
    })

    it('tells the user the account is locked for codes and keeps the challenge usable', async () => {
      const user = setupUser()
      server.use(
        http.post('/api/auth/login', () =>
          HttpResponse.json({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: CHALLENGE_TOKEN,
            user: null,
          }),
        ),
        http.post('/api/auth/2fa/verify', () =>
          HttpResponse.json(
            { title: 'Too Many Requests', detail: 'totp_locked', status: 429 },
            { status: 429, headers: { 'Retry-After': '900' } },
          ),
        ),
      )

      await renderApp({ path: '/login', status: 'anonymous' })

      await user.type(await screen.findByLabelText(/password/i), 'mypassword')
      await user.click(screen.getByRole('button', { name: /^sign in$/i }))

      await user.type(await screen.findByLabelText(/authenticator code/i), '111111')
      await user.click(screen.getByRole('button', { name: /verify/i }))

      expect(await screen.findByText(/too many wrong authenticator codes for this account/i)).toBeInTheDocument()
      expect(screen.getByLabelText(/authenticator code/i)).toBeEnabled()
    })

    it('clicking "Use backup code instead" switches to backup code mode', async () => {
      const user = setupUser()
      server.use(
        http.post('/api/auth/login', () =>
          HttpResponse.json({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: CHALLENGE_TOKEN,
            user: null,
          }),
        ),
      )

      await renderApp({ path: '/login', status: 'anonymous' })

      await user.type(await screen.findByLabelText(/password/i), 'mypassword')
      await user.click(screen.getByRole('button', { name: /^sign in$/i }))

      await screen.findByLabelText(/authenticator code/i)
      await user.click(screen.getByRole('button', { name: /use backup code instead/i }))

      expect(screen.getByLabelText(/backup code/i)).toBeInTheDocument()
      expect(screen.queryByLabelText(/authenticator code/i)).not.toBeInTheDocument()
      expect(screen.getByText(/enter a backup code/i)).toBeInTheDocument()
    })

    it('switches back to TOTP mode via "Use authenticator code instead"', async () => {
      const user = setupUser()
      server.use(
        http.post('/api/auth/login', () =>
          HttpResponse.json({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: CHALLENGE_TOKEN,
            user: null,
          }),
        ),
      )

      await renderApp({ path: '/login', status: 'anonymous' })

      await user.type(await screen.findByLabelText(/password/i), 'mypassword')
      await user.click(screen.getByRole('button', { name: /^sign in$/i }))

      await screen.findByLabelText(/authenticator code/i)
      await user.click(screen.getByRole('button', { name: /use backup code instead/i }))
      await screen.findByLabelText(/backup code/i)

      await user.click(screen.getByRole('button', { name: /use authenticator code instead/i }))

      expect(screen.getByLabelText(/authenticator code/i)).toBeInTheDocument()
      expect(screen.queryByLabelText(/backup code/i)).not.toBeInTheDocument()
    })

    it('successful backup code verification navigates to the post-auth landing', async () => {
      const user = setupUser()
      server.use(
        http.post('/api/auth/login', () =>
          HttpResponse.json({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: CHALLENGE_TOKEN,
            user: null,
          }),
        ),
        http.post('/api/auth/2fa/verify', () => HttpResponse.json(mockUserResponse)),
      )

      await renderApp({ path: '/login', status: 'anonymous' })

      await user.type(await screen.findByLabelText(/password/i), 'mypassword')
      await user.click(screen.getByRole('button', { name: /^sign in$/i }))

      await screen.findByLabelText(/authenticator code/i)
      await user.click(screen.getByRole('button', { name: /use backup code instead/i }))

      await user.type(await screen.findByLabelText(/backup code/i), 'AAAAA-BBBBB')
      await user.click(screen.getByRole('button', { name: /verify/i }))

      expect(await screen.findByRole('heading', { level: 1, name: /^Good (morning|afternoon|evening|night)$/ })).toBeInTheDocument()
    })

    it('shows "invalid or already-used backup code" when backup code is rejected', async () => {
      const user = setupUser()
      server.use(
        http.post('/api/auth/login', () =>
          HttpResponse.json({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: CHALLENGE_TOKEN,
            user: null,
          }),
        ),
        http.post('/api/auth/2fa/verify', () =>
          HttpResponse.json(
            { title: 'Invalid backup code', detail: 'unknown_or_used backup code', status: 401 },
            { status: 401 },
          ),
        ),
      )

      await renderApp({ path: '/login', status: 'anonymous' })

      await user.type(await screen.findByLabelText(/password/i), 'mypassword')
      await user.click(screen.getByRole('button', { name: /^sign in$/i }))

      await screen.findByLabelText(/authenticator code/i)
      await user.click(screen.getByRole('button', { name: /use backup code instead/i }))

      await user.type(await screen.findByLabelText(/backup code/i), 'XXXXX-YYYYY')
      await user.click(screen.getByRole('button', { name: /verify/i }))

      expect(await screen.findByText(/invalid or already-used backup code/i)).toBeInTheDocument()
    })

    it('"Back to login" link dismisses the 2FA screen and returns to the login form', async () => {
      const user = setupUser()
      server.use(
        http.post('/api/auth/login', () =>
          HttpResponse.json({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: CHALLENGE_TOKEN,
            user: null,
          }),
        ),
      )

      await renderApp({ path: '/login', status: 'anonymous' })

      await user.type(await screen.findByLabelText(/password/i), 'mypassword')
      await user.click(screen.getByRole('button', { name: /^sign in$/i }))

      await screen.findByText(/two-factor authentication/i)
      await user.click(screen.getByRole('button', { name: /back to login/i }))

      expect(await screen.findByRole('button', { name: /^sign in$/i })).toBeInTheDocument()
      expect(screen.queryByLabelText(/authenticator code/i)).not.toBeInTheDocument()
    })

    it('keeps the user on the 2FA screen with a visible error after challenge-expired, with input and verify disabled', async () => {
      const user = setupUser()
      server.use(
        http.post('/api/auth/login', () =>
          HttpResponse.json({
            requiresPasswordChange: false,
            requires2Fa: true,
            challengeToken: CHALLENGE_TOKEN,
            user: null,
          }),
        ),
        http.post('/api/auth/2fa/verify', () =>
          HttpResponse.json(
            { title: 'Challenge expired', detail: 'challenge_expired', status: 401 },
            { status: 401 },
          ),
        ),
      )

      await renderApp({ path: '/login', status: 'anonymous' })

      await user.type(await screen.findByLabelText(/password/i), 'mypassword')
      await user.click(screen.getByRole('button', { name: /^sign in$/i }))

      await user.type(await screen.findByLabelText(/authenticator code/i), '123456')
      await user.click(screen.getByRole('button', { name: /verify/i }))

      expect(await screen.findByText(/2fa challenge has expired/i)).toBeInTheDocument()
      const totpInput = screen.getByLabelText(/authenticator code/i)
      expect(totpInput).toBeDisabled()
      expect(screen.getByRole('button', { name: /verify/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /back to login/i })).toBeInTheDocument()
    })
  })

  describe('2FA challenge handed over in the query string', () => {
    it('opens the second-factor step for ?challengeToken=', async () => {
      await renderApp({ path: `/login?challengeToken=${CHALLENGE_TOKEN}`, status: 'anonymous' })

      expect(await screen.findByLabelText(/authenticator code/i)).toBeInTheDocument()
      expect(screen.queryByRole('button', { name: /^sign in$/i })).not.toBeInTheDocument()
    })

    it('offers the chooser when the handoff names more than one method', async () => {
      await renderApp({
        path: `/login?challengeToken=${CHALLENGE_TOKEN}&method=totp&method=backup_code`,
        status: 'anonymous',
      })

      expect(await screen.findByText(/choose how to verify your identity/i)).toBeInTheDocument()
      expect(screen.getByRole('radio', { name: /use authenticator app code/i })).toBeInTheDocument()
      expect(screen.getByRole('radio', { name: /use a backup code/i })).toBeInTheDocument()
    })

    it('verifies the handed-over challenge and lands on the dispatcher', async () => {
      const user = setupUser()
      server.use(http.post('/api/auth/2fa/verify', () => HttpResponse.json(mockUserResponse)))

      await renderApp({ path: `/login?challengeToken=${CHALLENGE_TOKEN}`, status: 'anonymous' })

      await user.type(await screen.findByLabelText(/authenticator code/i), '123456')
      await user.click(screen.getByRole('button', { name: /^verify$/i }))

      expect(await screen.findByRole('heading', { level: 1, name: /^Good (morning|afternoon|evening|night)$/ })).toBeInTheDocument()
    })

    it('backing out clears the handoff instead of resurrecting a spent challenge', async () => {
      const user = setupUser()

      const { router } = await renderApp({
        path: `/login?challengeToken=${CHALLENGE_TOKEN}`,
        status: 'anonymous',
      })

      await user.click(await screen.findByRole('button', { name: /back to login/i }))

      expect(await screen.findByRole('button', { name: /^sign in$/i })).toBeInTheDocument()
      expect(router.state.location.search).toBe('')
    })

    it('ignores an EMPTY ?challengeToken= and shows the credential form', async () => {
      await renderApp({ path: '/login?challengeToken=', status: 'anonymous' })

      expect(await screen.findByRole('button', { name: /^sign in$/i })).toBeInTheDocument()
      expect(screen.queryByLabelText(/authenticator code/i)).not.toBeInTheDocument()
    })

    it('NEVER sends a binding verifier that came from the URL', async () => {
      const user = setupUser()
      const storage = createMemoryStorage()
      vi.stubGlobal('localStorage', storage)
      storage.removeItem('reeve.2fa.binding')

      let sentBody: Record<string, unknown> | null = null
      server.use(
        http.post('/api/auth/2fa/verify', async ({ request }) => {
          sentBody = (await request.json()) as Record<string, unknown>
          return HttpResponse.json({ status: 401, detail: 'challenge_expired' }, { status: 401 })
        }),
      )

      await renderApp({
        path: `/login?challengeToken=${CHALLENGE_TOKEN}&bindingVerifier=attacker-supplied-value`,
        status: 'anonymous',
      })
      await user.type(await screen.findByLabelText(/authenticator code/i), '123456')
      await user.click(screen.getByRole('button', { name: /^verify$/i }))

      await screen.findByText(/2fa challenge has expired/i)
      expect(sentBody).not.toBeNull()
      expect(sentBody!.bindingVerifier).toBeUndefined()
      expect(JSON.stringify(sentBody)).not.toContain('attacker-supplied-value')
    })
  })
})
