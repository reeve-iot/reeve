import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { StepUpDialog } from '../StepUpDialog'
import { mintBindingVerifier, readBindingVerifier } from '../challengeBinding'
import { clearProviderRoundTrip, takeProviderHandoff } from '../stepUpProviderRoundTrip'

const realPublicKeyCredential = (globalThis as Record<string, unknown>).PublicKeyCredential
const realCredentials = (navigator as Navigator & { credentials?: unknown }).credentials
const realLocation = window.location

const ASSERTION_OPTIONS_JSON = JSON.stringify({
  challenge: 'AAAA',
  rpId: 'localhost',
  allowCredentials: [{ id: 'Y3JlZC0x', type: 'public-key' }],
  userVerification: 'preferred',
})

function fakeAssertion() {
  return {
    id: 'cred-1',
    rawId: new Uint8Array([1, 2, 3]).buffer,
    type: 'public-key',
    authenticatorAttachment: 'platform',
    getClientExtensionResults: () => ({}),
    response: {
      authenticatorData: new Uint8Array([4, 5, 6]).buffer,
      clientDataJSON: new Uint8Array([7, 8, 9]).buffer,
      signature: new Uint8Array([10, 11, 12]).buffer,
      userHandle: null,
    },
  }
}

const SETTLE = { timeout: 8000 }

describe('StepUpDialog', () => {
  afterEach(() => {
    clearProviderRoundTrip()
    Object.defineProperty(window, 'location', { value: realLocation, configurable: true })
    Object.defineProperty(globalThis, 'PublicKeyCredential', {
      value: realPublicKeyCredential, configurable: true, writable: true,
    })
    Object.defineProperty(navigator, 'credentials', {
      value: realCredentials, configurable: true, writable: true,
    })
  })

  it('writes the provider handoff with its purpose and non-secret resume context', async () => {
    const assign = vi.fn()
    Object.defineProperty(window, 'location', {
      configurable: true,
      value: { ...realLocation, assign },
    })
    const resumeContext = { instanceId: 'instance-1', fieldName: 'apiToken' }
    server.use(
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json({ challengeToken: 'challenge', availableMethods: ['provider'] })),
      http.get('/api/auth/login-options', () => HttpResponse.json({
        localLoginEnabled: true,
        oidcProviders: [{ id: '22222222-2222-2222-2222-222222222222', name: 'Acme SSO' }],
      })),
      http.post('/api/users/me/step-up/provider/begin', () =>
        HttpResponse.json({ authorizationUrl: 'https://identity.example/authorize?state=provider-state' })),
    )
    const user = setupUser()

    render(<StepUpDialog open purpose="reveal_secret" resumeContext={resumeContext} onConfirmed={vi.fn()} onCancel={vi.fn()} />)
    await user.click(await screen.findByRole('button', { name: /continue with acme sso/i }, SETTLE))

    expect(assign).toHaveBeenCalledWith('https://identity.example/authorize?state=provider-state')
    expect(takeProviderHandoff('provider-state')).toMatchObject({
      purpose: 'reveal_secret',
      resumeContext,
    })
  })

  function beginWith(availableMethods: string[]) {
    server.use(
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json({ challengeToken: 'tok', availableMethods })),
    )
  }

  const passkeyButton = () => screen.queryByRole('button', { name: /passkey/i })
  const totpField = () => screen.queryByLabelText(/authenticator code/i)
  const backupField = () => screen.queryByLabelText(/^backup code$/i)

  it('offers only the methods the server returned: totp alone', async () => {
    beginWith(['totp'])

    render(<StepUpDialog open purpose="disable_2fa" onConfirmed={vi.fn()} onCancel={vi.fn()} />)

    expect(await screen.findByLabelText(/authenticator code/i)).toBeInTheDocument()
    expect(backupField()).not.toBeInTheDocument()
    expect(passkeyButton()).not.toBeInTheDocument()
  })

  it('offers only the methods the server returned: backup_code alone', async () => {
    beginWith(['backup_code'])

    render(<StepUpDialog open purpose="disable_2fa" onConfirmed={vi.fn()} onCancel={vi.fn()} />)

    expect(await screen.findByLabelText(/^backup code$/i)).toBeInTheDocument()
    expect(totpField()).not.toBeInTheDocument()
    expect(passkeyButton()).not.toBeInTheDocument()
  })

  it('offers only the methods the server returned: webauthn alone', async () => {
    beginWith(['webauthn'])

    render(<StepUpDialog open purpose="revoke_credential" onConfirmed={vi.fn()} onCancel={vi.fn()} />)

    expect(await screen.findByRole('button', { name: /passkey/i })).toBeInTheDocument()
    expect(totpField()).not.toBeInTheDocument()
    expect(backupField()).not.toBeInTheDocument()
  })

  it('offers all three when the account can complete all three', async () => {
    beginWith(['totp', 'webauthn', 'backup_code'])

    render(<StepUpDialog open purpose="disable_2fa" onConfirmed={vi.fn()} onCancel={vi.fn()} />)

    expect(await screen.findByLabelText(/authenticator code/i)).toBeInTheDocument()
    expect(backupField()).toBeInTheDocument()
    expect(passkeyButton()).toBeInTheDocument()
  })

  it('hands the token back when a backup code is accepted', async () => {
    server.use(
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })),
      http.post('/api/users/me/step-up/verify', () =>
        HttpResponse.json({ stepUpToken: 'step-up-token', expiresAt: '2026-08-12T10:00:00Z' })),
    )
    const onConfirmed = vi.fn()
    const user = setupUser()

    render(<StepUpDialog open purpose="disable_2fa" onConfirmed={onConfirmed} onCancel={vi.fn()} />)

    await user.type(await screen.findByLabelText(/backup code/i), 'AAAAA-BBBBB')
    await user.click(screen.getByRole('button', { name: /confirm/i }))

    await waitFor(() => expect(onConfirmed).toHaveBeenCalledWith('step-up-token'), SETTLE)
  })

  it('reports a refusal without handing back a token', async () => {
    server.use(
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })),
      http.post('/api/users/me/step-up/verify', () =>
        HttpResponse.json({ status: 401, detail: 'expired_challenge' }, { status: 401 })),
    )
    const onConfirmed = vi.fn()
    const user = setupUser()

    render(<StepUpDialog open purpose="disable_2fa" onConfirmed={onConfirmed} onCancel={vi.fn()} />)

    await user.type(await screen.findByLabelText(/backup code/i), 'AAAAA-BBBBB')
    await user.click(screen.getByRole('button', { name: /confirm/i }))

    expect(await screen.findByText(/was not accepted/i, {}, SETTLE)).toBeInTheDocument()
    expect(onConfirmed).not.toHaveBeenCalled()
    expect(screen.queryByText(/expired_challenge/)).not.toBeInTheDocument()
  })

  describe('restart', () => {
    it('re-runs begin after it fails, and the ceremony completes', async () => {
      let beginCalls = 0
      server.use(
        http.post('/api/users/me/step-up/begin', () => {
          beginCalls += 1
          return beginCalls === 1
            ? HttpResponse.json({ title: 'Bad Gateway', detail: 'upstream', status: 502 }, { status: 502 })
            : HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })
        }),
        http.post('/api/users/me/step-up/verify', () =>
          HttpResponse.json({ stepUpToken: 'step-up-token', expiresAt: '2026-08-12T10:00:00Z' })),
      )
      const onConfirmed = vi.fn()
      const user = setupUser()

      render(<StepUpDialog open purpose="disable_2fa" onConfirmed={onConfirmed} onCancel={vi.fn()} />)

      expect(await screen.findByText(/could not be started/i, {}, SETTLE)).toBeInTheDocument()
      expect(screen.queryByLabelText(/backup code/i)).not.toBeInTheDocument()

      await user.click(screen.getByRole('button', { name: /try again/i }))

      await user.type(await screen.findByLabelText(/^backup code$/i, undefined, SETTLE), 'AAAAA-BBBBB')
      await user.click(screen.getByRole('button', { name: /^confirm$/i }))

      await waitFor(() => expect(onConfirmed).toHaveBeenCalledWith('step-up-token'), SETTLE)
      expect(beginCalls).toBe(2)
    })

    it('starts a NEW challenge, with a new binding verifier, when the user starts over', async () => {
      const beginVerifiers: (string | undefined)[] = []
      const challengeTokensVerified: string[] = []
      let beginCalls = 0
      server.use(
        http.post('/api/users/me/step-up/begin', async ({ request }) => {
          const body = (await request.json()) as { bindingVerifier?: string }
          beginVerifiers.push(body.bindingVerifier)
          beginCalls += 1
          return HttpResponse.json({ challengeToken: `tok-${beginCalls}`, availableMethods: ['backup_code'] })
        }),
        http.post('/api/users/me/step-up/verify', async ({ request }) => {
          const body = (await request.json()) as { challengeToken: string }
          challengeTokensVerified.push(body.challengeToken)
          return challengeTokensVerified.length === 1
            ? HttpResponse.json({ status: 401, detail: 'expired_challenge' }, { status: 401 })
            : HttpResponse.json({ stepUpToken: 'step-up-token', expiresAt: '2026-08-12T10:00:00Z' })
        }),
      )
      const onConfirmed = vi.fn()
      const user = setupUser()

      render(<StepUpDialog open purpose="disable_2fa" onConfirmed={onConfirmed} onCancel={vi.fn()} />)

      await user.type(await screen.findByLabelText(/^backup code$/i, undefined, SETTLE), 'AAAAA-BBBBB')
      await user.click(screen.getByRole('button', { name: /^confirm$/i }))
      await screen.findByText(/was not accepted/i, {}, SETTLE)

      await user.click(screen.getByRole('button', { name: /start over/i }))

      await user.type(await screen.findByLabelText(/^backup code$/i, undefined, SETTLE), 'CCCCC-DDDDD')
      await user.click(screen.getByRole('button', { name: /^confirm$/i }))

      await waitFor(() => expect(onConfirmed).toHaveBeenCalledWith('step-up-token'), SETTLE)
      expect(challengeTokensVerified).toEqual(['tok-1', 'tok-2'])
      expect(beginVerifiers[0]).toBeTruthy()
      expect(beginVerifiers[1]).toBeTruthy()
      expect(beginVerifiers[1]).not.toBe(beginVerifiers[0])
      expect(screen.queryByDisplayValue('AAAAA-BBBBB')).not.toBeInTheDocument()
    })

    it('says the confirmation EXPIRED once its five minutes are up, and drops the dead challenge', async () => {
      server.use(
        http.post('/api/users/me/step-up/begin', () =>
          HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })),
        http.post('/api/users/me/step-up/verify', () =>
          HttpResponse.json({ status: 401, detail: 'expired_challenge' }, { status: 401 })),
      )
      const user = setupUser()

      render(<StepUpDialog open purpose="disable_2fa" onConfirmed={vi.fn()} onCancel={vi.fn()} />)

      await user.type(await screen.findByLabelText(/^backup code$/i, undefined, SETTLE), 'AAAAA-BBBBB')

      const sixMinutesOn = Date.now() + 6 * 60 * 1000
      const clock = vi.spyOn(Date, 'now').mockReturnValue(sixMinutesOn)
      try {
        await user.click(screen.getByRole('button', { name: /^confirm$/i }))
        expect(await screen.findByText(/has expired/i, {}, SETTLE)).toBeInTheDocument()
      } finally {
        clock.mockRestore()
      }

      expect(screen.getByRole('button', { name: /^confirm$/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /try again/i })).toBeEnabled()
    })
  })

  describe('the login binding slot', () => {
    function memoryStorage(): Storage {
      const map = new Map<string, string>()
      return {
        get length() { return map.size },
        clear: () => map.clear(),
        getItem: (key: string) => map.get(key) ?? null,
        key: (index: number) => Array.from(map.keys())[index] ?? null,
        removeItem: (key: string) => { map.delete(key) },
        setItem: (key: string, value: string) => { map.set(key, value) },
      }
    }

    afterEach(() => vi.unstubAllGlobals())

    it('is neither overwritten nor cleared by a whole ceremony', async () => {
      vi.stubGlobal('localStorage', memoryStorage())
      const loginVerifier = mintBindingVerifier()

      let stepUpVerifier: string | undefined
      server.use(
        http.post('/api/users/me/step-up/begin', async ({ request }) => {
          stepUpVerifier = ((await request.json()) as { bindingVerifier?: string }).bindingVerifier
          return HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })
        }),
        http.post('/api/users/me/step-up/verify', () =>
          HttpResponse.json({ stepUpToken: 'step-up-token', expiresAt: '2026-08-12T10:00:00Z' })),
      )
      const onConfirmed = vi.fn()
      const user = setupUser()

      render(<StepUpDialog open purpose="disable_2fa" onConfirmed={onConfirmed} onCancel={vi.fn()} />)

      await user.type(await screen.findByLabelText(/backup code/i), 'AAAAA-BBBBB')
      await user.click(screen.getByRole('button', { name: /confirm/i }))
      await waitFor(() => expect(onConfirmed).toHaveBeenCalledWith('step-up-token'), SETTLE)

      expect(stepUpVerifier).toBeTruthy()
      expect(stepUpVerifier).not.toBe(loginVerifier)
      expect(readBindingVerifier()).toBe(loginVerifier)
    })
  })

  describe('passkey', () => {
    let getCredential: ReturnType<typeof vi.fn>

    beforeEach(() => {
      getCredential = vi.fn(async () => fakeAssertion())
      Object.defineProperty(globalThis, 'PublicKeyCredential', {
        value: function PublicKeyCredential() {}, configurable: true, writable: true,
      })
      Object.defineProperty(navigator, 'credentials', {
        value: { get: getCredential }, configurable: true, writable: true,
      })
    })

    it('drives the real platform authenticator and hands back the token', async () => {
      const beginAssertionBodies: { challengeToken?: string; bindingVerifier?: string }[] = []
      let beginVerifier: string | undefined
      let verifyAssertionVerifier: string | undefined

      server.use(
        http.post('/api/users/me/step-up/begin', async ({ request }) => {
          const body = (await request.json()) as { purpose?: string; bindingVerifier?: string }
          beginVerifier = body.bindingVerifier
          expect(body.purpose).toBe('revoke_credential')
          return HttpResponse.json({ challengeToken: 'tok', availableMethods: ['webauthn'] })
        }),
        http.post('/api/users/me/step-up/webauthn/begin-assertion', async ({ request }) => {
          beginAssertionBodies.push((await request.json()) as Record<string, string>)
          return HttpResponse.json({ challengeToken: 'tok', optionsJson: ASSERTION_OPTIONS_JSON })
        }),
        http.post('/api/users/me/step-up/webauthn/verify-assertion', async ({ request }) => {
          const body = (await request.json()) as { bindingVerifier?: string }
          verifyAssertionVerifier = body.bindingVerifier
          return HttpResponse.json({ stepUpToken: 'passkey-token', expiresAt: '2026-08-12T10:00:00Z' })
        }),
      )
      const onConfirmed = vi.fn()
      const user = setupUser()

      render(
        <StepUpDialog open purpose="revoke_credential" onConfirmed={onConfirmed} onCancel={vi.fn()} />,
      )

      await user.click(await screen.findByRole('button', { name: /passkey/i }))

      await waitFor(() => expect(onConfirmed).toHaveBeenCalledWith('passkey-token'), SETTLE)
      expect(getCredential).toHaveBeenCalledTimes(1)
      expect(beginAssertionBodies[0]?.challengeToken).toBe('tok')
      expect(beginVerifier).toBeTruthy()
      expect(beginAssertionBodies[0]?.bindingVerifier).toBe(beginVerifier)
      expect(verifyAssertionVerifier).toBe(beginVerifier)
    })
  })
})
