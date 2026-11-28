import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { SecuritySettingsPage } from '../SecuritySettingsPage'
import { rememberProviderProof } from '../stepUpProviderRoundTrip'

const SETTLE = { timeout: 8000 }

const STATUS_ENROLLED = {
  enrolled: true,
  confirmed: true,
  confirmedAt: '2026-08-01T00:00:00Z',
  lastUsedAt: null,
  remainingBackupCodes: 2,
}

const CREDENTIAL = {
  id: '00000000-0000-0000-0000-0000000000aa',
  friendlyName: 'YubiKey work',
  transports: ['usb'],
  createdAt: '2026-07-01T00:00:00Z',
  lastUsedAt: null,
}
const OTHER_CREDENTIAL = {
  ...CREDENTIAL,
  id: '00000000-0000-0000-0000-0000000000bb',
  friendlyName: 'YubiKey personal',
}

function stepUpSucceeds() {
  return [
    http.post('/api/users/me/step-up/begin', () =>
      HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })),
    http.post('/api/users/me/step-up/verify', () =>
      HttpResponse.json({ stepUpToken: 'step-up-token', expiresAt: '2026-08-12T10:00:00Z' })),
  ]
}

async function completeStepUp(user: ReturnType<typeof setupUser>) {
  await user.type(await screen.findByLabelText(/^backup code$/i, undefined, SETTLE), 'OLD01-AAAAA')
  await user.click(screen.getByRole('button', { name: /^confirm$/i }))
}

function returnWithProviderProof(
  purpose: 'add_factor' | 'disable_2fa' | 'revoke_credential' | 'regenerate_backup_codes' | 'create_password',
  resumeContext?: Record<string, string>,
) {
  rememberProviderProof({
    purpose,
    token: 'provider-step-up-token',
    expiresAt: '2099-01-01T00:00:00Z',
    returnTo: `${window.location.pathname}${window.location.search}`,
    resumeContext,
  })
}

describe('SecuritySettingsPage — step-up and backup-code regeneration', () => {
  beforeEach(() => {
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(STATUS_ENROLLED)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([])),
    )
  })

  it('shows the fresh codes after regeneration', async () => {
    let body: Record<string, unknown> | null = null
    server.use(
      ...stepUpSucceeds(),
      http.post('/api/users/me/2fa/backup-codes/regenerate', async ({ request }) => {
        body = (await request.json()) as Record<string, unknown>
        return HttpResponse.json({ backupCodes: ['NEW01-AAAAA', 'NEW02-BBBBB'] })
      }),
    )
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /generate new codes/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'hunter2')
    await user.click(screen.getByRole('button', { name: /^continue$/i }))
    await completeStepUp(user)

    expect(await screen.findByText('NEW01-AAAAA', {}, SETTLE)).toBeInTheDocument()
    expect(screen.getByText('NEW02-BBBBB')).toBeInTheDocument()
    expect(body).toMatchObject({ stepUpToken: 'step-up-token', currentPassword: 'hunter2' })
  })

  it('gates the regenerated sheet behind the same acknowledgement as enrolment', async () => {
    server.use(
      ...stepUpSucceeds(),
      http.post('/api/users/me/2fa/backup-codes/regenerate', () =>
        HttpResponse.json({ backupCodes: ['NEW01-AAAAA', 'NEW02-BBBBB'] })),
    )
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /generate new codes/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'hunter2')
    await user.click(screen.getByRole('button', { name: /^continue$/i }))
    await completeStepUp(user)

    await screen.findByText('NEW01-AAAAA', {}, SETTLE)
    expect(screen.getByRole('button', { name: /^done$/i })).toBeDisabled()
    await user.click(screen.getByRole('checkbox', { name: /i have saved these backup codes/i }))
    expect(screen.getByRole('button', { name: /^done$/i })).toBeEnabled()
  })

  it('does not call zero remaining codes a success', async () => {
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json({
        enrolled: true, confirmed: true, confirmedAt: '2026-08-01T00:00:00Z',
        lastUsedAt: null, remainingBackupCodes: 0,
      })),
    )
    render(<SecuritySettingsPage />)

    const spent = await screen.findByText(/every backup code has been used/i)
    expect(spent.closest('.MuiAlert-root')!.className).not.toMatch(/colorSuccess/)
  })

  it('threads a step-up token through disabling 2FA', async () => {
    let body: Record<string, unknown> | null = null
    server.use(
      ...stepUpSucceeds(),
      http.delete('/api/users/me/2fa', async ({ request }) => {
        body = (await request.json()) as Record<string, unknown>
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /disable 2fa/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'hunter2')
    await user.click(screen.getByRole('button', { name: /^disable 2fa$/i }))
    await completeStepUp(user)

    await waitFor(
      () => expect(body).toMatchObject({ stepUpToken: 'step-up-token', currentPassword: 'hunter2' }),
      SETTLE,
    )
  })

  it('threads a step-up token through revoking a security key', async () => {
    let body: Record<string, unknown> | null = null
    server.use(
      ...stepUpSucceeds(),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([CREDENTIAL])),
      http.delete(`/api/users/me/2fa/webauthn/credentials/${CREDENTIAL.id}`, async ({ request }) => {
        body = (await request.json()) as Record<string, unknown>
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('tab', { name: /security keys/i }))
    await user.click(await screen.findByRole('button', { name: /revoke yubikey work/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'hunter2')
    await user.click(screen.getByRole('button', { name: /^revoke$/i }))
    await completeStepUp(user)

    await waitFor(
      () => expect(body).toMatchObject({ stepUpToken: 'step-up-token', currentPassword: 'hunter2' }),
      SETTLE,
    )
  })

  it('resumes provider-backed regeneration after the user confirms the write again', async () => {
    let body: Record<string, unknown> | null = null
    server.use(http.post('/api/users/me/2fa/backup-codes/regenerate', async ({ request }) => {
      body = (await request.json()) as Record<string, unknown>
      return HttpResponse.json({ backupCodes: ['PROVIDER-ONE'] })
    }))
    returnWithProviderProof('regenerate_backup_codes')
    const user = setupUser()
    render(<SecuritySettingsPage />)
    await screen.findByText(/confirmation for regenerate backup codes is ready/i, {}, SETTLE)
    await user.click(await screen.findByRole('button', { name: /generate new codes/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'hunter2')
    await user.click(screen.getByRole('button', { name: /^continue$/i }))

    expect(await screen.findByText('PROVIDER-ONE', {}, SETTLE)).toBeInTheDocument()
    expect(body).toMatchObject({ stepUpToken: 'provider-step-up-token', currentPassword: 'hunter2' })
    expect(screen.queryByText(/confirm it's you/i)).not.toBeInTheDocument()
  })

  it('resumes provider-backed 2FA disable after the user confirms the write again', async () => {
    let body: Record<string, unknown> | null = null
    server.use(http.delete('/api/users/me/2fa', async ({ request }) => {
      body = (await request.json()) as Record<string, unknown>
      return new HttpResponse(null, { status: 204 })
    }))
    returnWithProviderProof('disable_2fa')
    const user = setupUser()
    render(<SecuritySettingsPage />)
    await screen.findByText(/confirmation for disable two-factor authentication is ready/i, {}, SETTLE)
    await user.click(await screen.findByRole('button', { name: /disable 2fa/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'hunter2')
    await user.click(screen.getByRole('button', { name: /^disable 2fa$/i }))

    await waitFor(() => expect(body).toMatchObject({ stepUpToken: 'provider-step-up-token', currentPassword: 'hunter2' }), SETTLE)
    expect(screen.queryByText(/confirm it's you/i)).not.toBeInTheDocument()
  })

  it('resumes provider-backed revocation only for the credential that started it', async () => {
    let body: Record<string, unknown> | null = null
    server.use(
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([CREDENTIAL])),
      http.delete(`/api/users/me/2fa/webauthn/credentials/${CREDENTIAL.id}`, async ({ request }) => {
        body = (await request.json()) as Record<string, unknown>
        return new HttpResponse(null, { status: 204 })
      }),
    )
    returnWithProviderProof('revoke_credential', { credentialId: CREDENTIAL.id })
    const user = setupUser()
    render(<SecuritySettingsPage />)
    await screen.findByText(/confirmation for remove a security key is ready/i, {}, SETTLE)
    await user.click(await screen.findByRole('tab', { name: /security keys/i }))
    await user.click(await screen.findByRole('button', { name: /revoke yubikey work/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'hunter2')
    await user.click(screen.getByRole('button', { name: /^revoke$/i }))

    await waitFor(() => expect(body).toMatchObject({ stepUpToken: 'provider-step-up-token', currentPassword: 'hunter2' }), SETTLE)
    expect(screen.queryByText(/confirm it's you/i)).not.toBeInTheDocument()
  })

  it('refuses a credential proof when the user selects a different security key', async () => {
    let revokeRequests = 0
    server.use(
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([CREDENTIAL, OTHER_CREDENTIAL])),
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json({ challengeToken: 'new-challenge', availableMethods: ['backup_code'] })),
      http.delete(`/api/users/me/2fa/webauthn/credentials/${OTHER_CREDENTIAL.id}`, () => {
        revokeRequests += 1
        return new HttpResponse(null, { status: 204 })
      }),
    )
    returnWithProviderProof('revoke_credential', { credentialId: CREDENTIAL.id })
    const user = setupUser()
    render(<SecuritySettingsPage />)
    await screen.findByText(/confirmation for remove a security key is ready/i, {}, SETTLE)
    await user.click(await screen.findByRole('tab', { name: /security keys/i }))
    await user.click(await screen.findByRole('button', { name: /revoke yubikey personal/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'hunter2')
    await user.click(screen.getByRole('button', { name: /^revoke$/i }))

    expect(await screen.findByText("Confirm it's you", {}, SETTLE)).toBeInTheDocument()
    expect(within(screen.getByRole('dialog')).getByText(/different action and cannot be reused/i)).toBeInTheDocument()
    expect(revokeRequests).toBe(0)
  })

  it('resumes first-password creation with the provider proof', async () => {
    let body: Record<string, unknown> | null = null
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json({ ...STATUS_ENROLLED, hasPassword: false })),
      http.post('/api/users/me/password/create', async ({ request }) => {
        body = (await request.json()) as Record<string, unknown>
        return new HttpResponse(null, { status: 204 })
      }),
    )
    returnWithProviderProof('create_password')
    const user = setupUser()
    render(<SecuritySettingsPage />)
    await screen.findByText(/confirmation for create a password is ready/i, {}, SETTLE)
    await user.click(await screen.findByRole('tab', { name: /create password/i }))
    await user.type(await screen.findByLabelText(/^Create password$/i), 'NewSecret!123')
    await user.type(await screen.findByLabelText(/^Confirm password$/i), 'NewSecret!123')
    await user.click(screen.getByRole('button', { name: /^create password$/i }))

    await waitFor(() => expect(body).toMatchObject({
      stepUpToken: 'provider-step-up-token', newPassword: 'NewSecret!123', confirmNewPassword: 'NewSecret!123',
    }), SETTLE)
    expect(screen.queryByRole('dialog', { name: /confirm it's you/i })).not.toBeInTheDocument()
  })

  it('resumes TOTP enrolment with a returned add-factor proof', async () => {
    let body: Record<string, unknown> | null = null
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json({
        enrolled: false, confirmed: false, confirmedAt: null, lastUsedAt: null, remainingBackupCodes: 0,
        hasPassword: true,
      })),
      http.post('/api/users/me/2fa/enroll', async ({ request }) => {
        body = (await request.json()) as Record<string, unknown>
        return HttpResponse.json({ secret: 'JBSWY3DPEHPK3PXP', qrCodeUrl: 'otpauth://totp/test', backupCodes: [] })
      }),
    )
    returnWithProviderProof('add_factor', { flow: 'totp' })
    const user = setupUser()
    render(<SecuritySettingsPage />)
    await screen.findByText(/confirmation for add a sign-in method is ready/i, {}, SETTLE)
    await user.click(await screen.findByRole('button', { name: /enroll 2fa/i }))

    expect(await screen.findByLabelText('2FA QR code', {}, SETTLE)).toBeInTheDocument()
    expect(body).toEqual({ stepUpToken: 'provider-step-up-token' })
    expect(screen.queryByText(/confirm it's you/i)).not.toBeInTheDocument()
  })

  it('retries a wrong password against the same proof, without a second ceremony', async () => {
    let verifyCalls = 0
    let regenerateCalls = 0
    server.use(
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })),
      http.post('/api/users/me/step-up/verify', () => {
        verifyCalls += 1
        return HttpResponse.json({ stepUpToken: 'step-up-token', expiresAt: '2026-08-12T10:00:00Z' })
      }),
      http.post('/api/users/me/2fa/backup-codes/regenerate', () => {
        regenerateCalls += 1
        return regenerateCalls === 1
          ? HttpResponse.json({ title: 'Unauthorized', detail: 'Invalid password', status: 401 }, { status: 401 })
          : HttpResponse.json({ backupCodes: ['NEW01-AAAAA'] })
      }),
    )
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /generate new codes/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'wrong')
    await user.click(screen.getByRole('button', { name: /^continue$/i }))
    await completeStepUp(user)

    expect(await screen.findByText(/will not use another backup code/i, {}, SETTLE)).toBeInTheDocument()

    await user.clear(screen.getByLabelText(/current password/i))
    await user.type(screen.getByLabelText(/current password/i), 'hunter2')
    await user.click(screen.getByRole('button', { name: /^continue$/i }))

    expect(await screen.findByText('NEW01-AAAAA', {}, SETTLE)).toBeInTheDocument()
    expect(verifyCalls).toBe(1)
    expect(regenerateCalls).toBe(2)
  })

  it('sends the user back through a ceremony when the proof is gone, and names the cost', async () => {
    let verifyCalls = 0
    let regenerateCalls = 0
    server.use(
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json({ challengeToken: 'tok', availableMethods: ['backup_code'] })),
      http.post('/api/users/me/step-up/verify', () => {
        verifyCalls += 1
        return HttpResponse.json({ stepUpToken: 'step-up-token', expiresAt: '2026-08-12T10:00:00Z' })
      }),
      http.post('/api/users/me/2fa/backup-codes/regenerate', () => {
        regenerateCalls += 1
        return regenerateCalls === 1
          ? HttpResponse.json({ title: 'Bad Request', detail: 'step_up_required', status: 400 }, { status: 400 })
          : HttpResponse.json({ backupCodes: ['NEW01-AAAAA'] })
      }),
    )
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /generate new codes/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'hunter2')
    await user.click(screen.getByRole('button', { name: /^continue$/i }))
    await completeStepUp(user)

    expect(await screen.findByText(/uses up another one/i, {}, SETTLE)).toBeInTheDocument()
    expect(screen.queryByText(/step_up_required/)).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /^continue$/i }))
    await completeStepUp(user)

    expect(await screen.findByText('NEW01-AAAAA', {}, SETTLE)).toBeInTheDocument()
    expect(verifyCalls).toBe(2)
  })

  describe('copying the codes', () => {
    const realClipboard = Object.getOwnPropertyDescriptor(navigator, 'clipboard')

    afterEach(() => {
      if (realClipboard) {
        Object.defineProperty(navigator, 'clipboard', realClipboard)
      } else {
        Reflect.deleteProperty(navigator as unknown as Record<string, unknown>, 'clipboard')
      }
    })

    async function revealFreshCodes(user: ReturnType<typeof setupUser>) {
      server.use(
        ...stepUpSucceeds(),
        http.post('/api/users/me/2fa/backup-codes/regenerate', () =>
          HttpResponse.json({ backupCodes: ['NEW01-AAAAA', 'NEW02-BBBBB'] })),
      )
      render(<SecuritySettingsPage />)
      await user.click(await screen.findByRole('button', { name: /generate new codes/i }))
      await user.type(await screen.findByLabelText(/current password/i), 'hunter2')
      await user.click(screen.getByRole('button', { name: /^continue$/i }))
      await completeStepUp(user)
      await screen.findByText('NEW01-AAAAA', {}, SETTLE)
    }

    it('says so when the browser will not give the page a clipboard', async () => {
      const user = setupUser()
      Object.defineProperty(navigator, 'clipboard', { value: undefined, configurable: true, writable: true })

      await revealFreshCodes(user)
      await user.click(screen.getByRole('button', { name: /copy all codes/i }))

      expect(await screen.findByText(/would not let the page use the clipboard/i, {}, SETTLE))
        .toBeInTheDocument()
      expect(screen.getByText('NEW01-AAAAA')).toBeInTheDocument()
    })

    it('confirms a copy that actually happened', async () => {
      const writeText = vi.fn(async () => undefined)
      const user = setupUser()
      Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true, writable: true })

      await revealFreshCodes(user)
      await user.click(screen.getByRole('button', { name: /copy all codes/i }))

      expect(await screen.findByText(/copied to the clipboard/i, {}, SETTLE)).toBeInTheDocument()
      expect(writeText).toHaveBeenCalledWith('NEW01-AAAAA\nNEW02-BBBBB')
    })
  })

  it('reports a refused step-up without leaking the server token', async () => {
    server.use(
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json(
          { title: 'Bad Request', detail: 'binding_verifier_required', status: 400 },
          { status: 400 },
        )),
    )
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /generate new codes/i }))
    await user.type(await screen.findByLabelText(/current password/i), 'hunter2')
    await user.click(screen.getByRole('button', { name: /^continue$/i }))

    expect(await screen.findByText(/could not be started/i, {}, SETTLE)).toBeInTheDocument()
    expect(screen.queryByText(/binding_verifier_required/)).not.toBeInTheDocument()
  })
})
