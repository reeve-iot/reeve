import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../../test/userEvent'
import { describe, expect, it, vi } from 'vitest'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { StepUpDialog } from '../StepUpDialog'
import { SecuritySettingsPage } from '../SecuritySettingsPage'

const SETTLE = { timeout: 8000 }

const FORBIDDEN_ADVICE = /administrator to set a password|ask an administrator to set/i

function beginWith(availableMethods: string[], noMethodsReason?: string) {
  server.use(
    http.post('/api/users/me/step-up/begin', () =>
      HttpResponse.json({ challengeToken: 'tok', availableMethods, noMethodsReason })),
  )
}

function withOneProvider(name = 'Acme SSO') {
  server.use(
    http.get('/api/auth/login-options', () =>
      HttpResponse.json({
        localLoginEnabled: true,
        oidcProviders: [{ id: '22222222-2222-2222-2222-222222222222', name }],
      })),
  )
}

const passwordField = () => screen.queryByLabelText(/account password/i)
const providerButton = () => screen.queryByRole('button', { name: /continue with/i })
const totpField = () => screen.queryByLabelText(/authenticator code/i)

function renderDialog(purpose: 'add_factor' | 'create_password' = 'add_factor') {
  const onConfirmed = vi.fn()
  render(
    <StepUpDialog open purpose={purpose} onConfirmed={onConfirmed} onCancel={vi.fn()} />,
  )
  return { onConfirmed }
}

describe('StepUpDialog — the fallback methods', () => {
  it('offers a password box when the server offers `password`', async () => {
    beginWith(['password'])
    renderDialog()

    expect(await screen.findByLabelText(/account password/i, {}, SETTLE)).toBeInTheDocument()
    expect(totpField()).not.toBeInTheDocument()
  })

  it('offers a named provider round trip when the server offers `provider`', async () => {
    withOneProvider('Acme SSO')
    beginWith(['provider'])
    renderDialog()

    const button = await screen.findByRole('button', { name: /continue with/i }, SETTLE)
    await waitFor(() => expect(button).toHaveAccessibleName(/acme sso/i), SETTLE)
  })

  it('offers NEITHER fallback when the account still has a second factor', async () => {
    withOneProvider()
    beginWith(['totp'])
    renderDialog()

    expect(await screen.findByLabelText(/authenticator code/i, {}, SETTLE)).toBeInTheDocument()

    expect(passwordField()).not.toBeInTheDocument()
    expect(providerButton()).not.toBeInTheDocument()
  })

  it('explains an empty list instead of standing open with nothing to press', async () => {
    beginWith([], 'no_sign_in_method')
    renderDialog()

    expect(await screen.findByText(/nothing on this account to confirm/i, {}, SETTLE))
      .toBeInTheDocument()

    expect(passwordField()).not.toBeInTheDocument()
    expect(providerButton()).not.toBeInTheDocument()
    expect(totpField()).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^confirm$/i })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /cancel/i })).toBeInTheDocument()
  })

  it('never tells the user to have an administrator set their password — no sign-in method', async () => {
    beginWith([], 'no_sign_in_method')
    renderDialog()

    const alert = await screen.findByRole('alert', {}, SETTLE)
    expect(alert).not.toHaveTextContent(FORBIDDEN_ADVICE)
    expect(alert).toHaveTextContent(/docs\/architecture\/security\/authentication\.md/i)
    expect(alert).toHaveTextContent(/nobody should set a password on your behalf/i)
  })

  it('blames the SERVER, not the account, when the host cannot check a registered key', async () => {
    beginWith([], 'factor_not_verifiable_here')
    renderDialog()

    const alert = await screen.findByRole('alert', {}, SETTLE)
    expect(alert).not.toHaveTextContent(FORBIDDEN_ADVICE)
    expect(alert).toHaveTextContent(/your key and your account are fine/i)
    expect(alert).toHaveTextContent(/webauthn setting/i)
    expect(alert).not.toHaveTextContent(/docs\/operations\/2fa\.md/i)
  })

  it('says less, not something wrong, when the server names no cause', async () => {
    beginWith([])
    renderDialog()

    const alert = await screen.findByRole('alert', {}, SETTLE)
    expect(alert).not.toHaveTextContent(FORBIDDEN_ADVICE)
    expect(alert).toHaveTextContent(/ask whoever operates this reeve server/i)
    expect(alert).not.toHaveTextContent(/docs\/operations\/2fa\.md/i)
  })

  it('degrades an unrecognised reason to the same remedy-free sentence', async () => {
    beginWith([], 'a_reason_from_the_future')
    renderDialog()

    const alert = await screen.findByRole('alert', {}, SETTLE)
    expect(alert).toHaveTextContent(/ask whoever operates this reeve server/i)
    expect(alert).not.toHaveTextContent(FORBIDDEN_ADVICE)
  })
})

describe('an enrolment refused with step_up_required', () => {
  const STATUS_NO_FACTOR = {
    enrolled: false,
    confirmed: false,
    confirmedAt: null,
    lastUsedAt: null,
    remainingBackupCodes: 0,
    twoFactorEnabled: false,
    activePasskeys: 0,
  }

  it('re-opens the ceremony rather than printing the raw detail', async () => {
    const user = setupUser()
    let enrolCalls = 0

    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(STATUS_NO_FACTOR)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([])),
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json({ challengeToken: 'tok', availableMethods: ['password'] })),
      http.post('/api/users/me/step-up/verify-password', () =>
        HttpResponse.json({ stepUpToken: 'proof-1', expiresAt: '2099-01-01T00:00:00Z' })),
      http.post('/api/users/me/2fa/enroll', () => {
        enrolCalls += 1
        return HttpResponse.json(
          { status: 403, detail: 'step_up_required' },
          { status: 403 },
        )
      }),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }, SETTLE))

    const password = await screen.findByLabelText(/account password/i, {}, SETTLE)
    await user.type(password, 'hunter2')
    await user.click(screen.getByRole('button', { name: /^confirm$/i }))

    await waitFor(() => expect(enrolCalls).toBe(1), SETTLE)

    await waitFor(() => expect(screen.getByLabelText(/account password/i)).toBeInTheDocument(), SETTLE)
    expect(screen.queryByText(/step_up_required/i)).not.toBeInTheDocument()
  })

  it('does not run a second ceremony when the refusal was not about the proof', async () => {
    const user = setupUser()
    let beginCalls = 0

    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(STATUS_NO_FACTOR)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([])),
      http.post('/api/users/me/step-up/begin', () => {
        beginCalls += 1
        return HttpResponse.json({ challengeToken: 'tok', availableMethods: ['password'] })
      }),
      http.post('/api/users/me/step-up/verify-password', () =>
        HttpResponse.json({ stepUpToken: 'proof-1', expiresAt: '2099-01-01T00:00:00Z' })),
      http.post('/api/users/me/2fa/enroll', () =>
        HttpResponse.json({ status: 409, detail: 'already_enrolled' }, { status: 409 })),
    )

    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }, SETTLE))
    await user.type(await screen.findByLabelText(/account password/i, {}, SETTLE), 'hunter2')
    await user.click(screen.getByRole('button', { name: /^confirm$/i }))

    const dialog = await screen.findByRole('dialog', {}, SETTLE)
    await waitFor(
      () => expect(within(dialog).getByText(/already enrolled/i)).toBeInTheDocument(),
      SETTLE,
    )
    expect(beginCalls).toBe(1)
  })
})
