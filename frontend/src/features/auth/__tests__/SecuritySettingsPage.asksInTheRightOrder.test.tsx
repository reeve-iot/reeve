import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { SecuritySettingsPage } from '../SecuritySettingsPage'
import { matchesStepUpActionContext } from '../stepUpActionContext'
import { clearProviderRoundTrip, rememberProviderProof } from '../stepUpProviderRoundTrip'

const SETTLE = { timeout: 8000 }
afterEach(() => vi.useRealTimers())

function status(overrides: Record<string, unknown> = {}) {
  return {
    enrolled: false,
    confirmed: false,
    confirmedAt: null,
    lastUsedAt: null,
    remainingBackupCodes: 0,
    twoFactorEnabled: false,
    activePasskeys: 0,
    hasPassword: false,
    ...overrides,
  }
}

function stepUpOffersProvider() {
  return [
    http.post('/api/users/me/step-up/begin', () =>
      HttpResponse.json({ challengeToken: 'tok', availableMethods: ['provider'] })),
    http.get('/api/auth/login-options', () =>
      HttpResponse.json({
        localLoginEnabled: true,
        oidcProviders: [{ id: '22222222-2222-2222-2222-222222222222', name: 'Keycloak' }],
      })),
  ]
}

function stepUpSucceedsWithBackupCode() {
  return [
    http.post('/api/users/me/step-up/begin', () =>
      HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })),
    http.post('/api/users/me/step-up/verify', () =>
      HttpResponse.json({ stepUpToken: 'step-up-token', expiresAt: '2099-01-01T00:00:00Z' })),
  ]
}

async function answerTheCeremony(user: ReturnType<typeof setupUser>) {
  await user.type(await screen.findByLabelText(/^backup code$/i, undefined, SETTLE), 'OLD01-AAAAA')
  await user.click(screen.getByRole('button', { name: /^confirm$/i }))
}

const passwordTab = () => screen.getByRole('tab', { name: /password/i })

const enrolDialog = () => screen.queryByText('Set up two-factor authentication')
const stepUpDialog = () => screen.queryByText("Confirm it's you")
const friendlyNameField = () => screen.queryByLabelText(/friendly name/i)

beforeEach(() => {
  clearProviderRoundTrip()
  server.use(
    http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([])),
  )
})

describe('the password tab stops asking a question the server already answered', () => {
  it('reads as CREATING a password when the account has none', async () => {
    const user = setupUser()
    server.use(http.get('/api/users/me/2fa/status', () => HttpResponse.json(status())))
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('tab', { name: /password/i }, SETTLE))

    await waitFor(() => expect(passwordTab()).toHaveTextContent(/create password/i), SETTLE)
    expect(passwordTab()).not.toHaveTextContent(/change password/i)

    expect(screen.queryByRole('button', { name: /this account has no password yet/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /i do have a password/i })).not.toBeInTheDocument()
    expect(screen.queryByLabelText(/current password/i)).not.toBeInTheDocument()
  })

  it('reads as CHANGING a password when the account has one', async () => {
    const user = setupUser()
    server.use(http.get('/api/users/me/2fa/status', () =>
      HttpResponse.json(status({ hasPassword: true }))))
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('tab', { name: /password/i }, SETTLE))

    await waitFor(() => expect(passwordTab()).toHaveTextContent(/change password/i), SETTLE)
    expect(await screen.findByLabelText(/current password/i, undefined, SETTLE)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /this account has no password yet/i })).not.toBeInTheDocument()
  })

  it('lets the SERVER correct it when the two disagree', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(status({ hasPassword: true }))),
      http.post('/api/users/me/password', () =>
        HttpResponse.json({ status: 409, detail: 'no_password_to_change' }, { status: 409 })),
    )
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('tab', { name: /password/i }, SETTLE))
    await user.type(await screen.findByLabelText(/current password/i, undefined, SETTLE), 'whatever')
    await user.type(screen.getByLabelText(/^new password$/i), 'NewSecret!123')
    await user.type(screen.getByLabelText(/confirm new password/i), 'NewSecret!123')
    await user.click(screen.getByRole('button', { name: /^change password$/i }))

    await waitFor(() => expect(passwordTab()).toHaveTextContent(/create password/i), SETTLE)
    expect(screen.queryByLabelText(/current password/i)).not.toBeInTheDocument()
  })
})

describe('provider proofs return to Security Settings with their original purpose', () => {
  it('shows and discards a proof for a different purpose', async () => {
    server.use(http.get('/api/users/me/2fa/status', () => HttpResponse.json(status())))
    rememberProviderProof({
      purpose: 'reveal_secret', token: 'wrong-purpose', expiresAt: '2099-01-01T00:00:00Z',
      returnTo: `${window.location.pathname}${window.location.search}`,
    })
    render(<SecuritySettingsPage />)
    expect(await screen.findByText(/did not match this action and was discarded/i, {}, SETTLE)).toBeInTheDocument()
    expect(window.sessionStorage.getItem('reeve.stepup.proof')).toBeNull()
  })

  it('shows and discards a proof after the server-reported expiry', async () => {
    vi.useFakeTimers({ toFake: ['Date'] })
    vi.setSystemTime(new Date('2026-10-07T12:00:00Z'))
    server.use(http.get('/api/users/me/2fa/status', () => HttpResponse.json(status())))
    rememberProviderProof({
      purpose: 'create_password', token: 'expired', expiresAt: '2026-10-07T12:05:00Z',
      returnTo: `${window.location.pathname}${window.location.search}`,
    })
    vi.setSystemTime(new Date('2026-10-07T12:05:00Z'))
    render(<SecuritySettingsPage />)
    expect(await screen.findByText(/confirmation expired/i, {}, SETTLE)).toBeInTheDocument()
    expect(window.sessionStorage.getItem('reeve.stepup.proof')).toBeNull()
  })

  it('does not reuse a credential proof for a different credential and preserves grouped factor flows', () => {
    expect(matchesStepUpActionContext({ credentialId: 'credential-a' }, { credentialId: 'credential-b' })).toBe(false)
    expect(matchesStepUpActionContext({ flow: 'totp' }, { flow: 'totp' })).toBe(true)
    expect(matchesStepUpActionContext({ flow: 'totp' }, { flow: 'webauthn' })).toBe(false)
  })

  it.each(['add_factor', 'disable_2fa', 'revoke_credential', 'regenerate_backup_codes', 'create_password'] as const)(
    'accepts a matching %s proof once and asks the user to choose the action again',
    async (purpose) => {
      server.use(http.get('/api/users/me/2fa/status', () => HttpResponse.json(status())))
      rememberProviderProof({
        purpose,
        token: `proof-${purpose}`,
        expiresAt: '2099-01-01T00:00:00Z',
        returnTo: `${window.location.pathname}${window.location.search}`,
        resumeContext: purpose === 'add_factor' ? { flow: 'totp' } : undefined,
      })

      render(<SecuritySettingsPage />)

      expect(await screen.findByText(/confirmation for .* is ready/i, {}, SETTLE)).toBeInTheDocument()
      expect(window.sessionStorage.getItem('reeve.stepup.proof')).toBeNull()
    },
  )
})

describe('the enrolment dialog waits for the ceremony that gates it', () => {
  it('does not stack an empty dialog under the confirmation', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(status())),
      ...stepUpOffersProvider(),
    )
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }, SETTLE))

    await waitFor(() => expect(stepUpDialog()).toBeInTheDocument(), SETTLE)
    expect(enrolDialog()).not.toBeInTheDocument()
  })

  it('leaves nothing behind when the ceremony is cancelled', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(status())),
      ...stepUpOffersProvider(),
    )
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }, SETTLE))
    await waitFor(() => expect(stepUpDialog()).toBeInTheDocument(), SETTLE)
    await user.click(screen.getByRole('button', { name: /cancel/i }))

    await waitFor(() => expect(stepUpDialog()).not.toBeInTheDocument(), SETTLE)
    expect(enrolDialog()).not.toBeInTheDocument()
  })

  it('opens WITH its content once the ceremony succeeds', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(status())),
      ...stepUpSucceedsWithBackupCode(),
      http.post('/api/users/me/2fa/enroll', () =>
        HttpResponse.json({
          secret: 'JBSWY3DPEHPK3PXP',
          qrCodeUrl: 'otpauth://totp/Reeve:alice?secret=JBSWY3DPEHPK3PXP',
          backupCodes: ['AAAA1-BBBB2'],
        })),
    )
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }, SETTLE))
    await answerTheCeremony(user)

    await waitFor(() => expect(enrolDialog()).toBeInTheDocument(), SETTLE)
    expect(await screen.findByText('JBSWY3DPEHPK3PXP', undefined, SETTLE)).toBeInTheDocument()
    expect(screen.getByRole('img', { name: /2fa qr code/i })).toBeInTheDocument()
  })
})

describe('adding a security key runs the check that can refuse first', () => {
  it('does not ask for a label before the confirmation', async () => {
    const user = setupUser()
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(status())),
      ...stepUpOffersProvider(),
    )
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('tab', { name: /security keys/i }, SETTLE))
    await user.click(await screen.findByRole('button', { name: /add security key/i }, SETTLE))

    await waitFor(() => expect(stepUpDialog()).toBeInTheDocument(), SETTLE)
    expect(friendlyNameField()).not.toBeInTheDocument()
  })

  it('asks for the label once the confirmation has succeeded, and spends one ceremony', async () => {
    const user = setupUser()
    let beginBody: Record<string, unknown> | null = null
    let ceremonies = 0
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(status())),
      http.post('/api/users/me/step-up/begin', () => {
        ceremonies += 1
        return HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })
      }),
      http.post('/api/users/me/step-up/verify', () =>
        HttpResponse.json({ stepUpToken: 'step-up-token', expiresAt: '2099-01-01T00:00:00Z' })),
      http.post('/api/users/me/2fa/webauthn/begin-enrollment', async ({ request }) => {
        beginBody = (await request.json()) as Record<string, unknown>
        return HttpResponse.json({ challengeToken: 'wa-tok', optionsJson: '{}' })
      }),
    )
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('tab', { name: /security keys/i }, SETTLE))
    await user.click(await screen.findByRole('button', { name: /add security key/i }, SETTLE))
    await answerTheCeremony(user)

    const name = await screen.findByLabelText(/friendly name/i, undefined, SETTLE)
    await user.type(name, 'YubiKey work')
    await user.click(screen.getByRole('button', { name: /^add security key$/i }))

    await waitFor(() => expect(beginBody).toMatchObject({
      friendlyName: 'YubiKey work',
      stepUpToken: 'step-up-token',
    }), SETTLE)

    expect(ceremonies).toBe(1)
  })
})
