import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../../test/userEvent'
import { beforeEach, describe, expect, it } from 'vitest'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { SecuritySettingsPage } from '../SecuritySettingsPage'

const SETTLE = { timeout: 8000 }

const CREDENTIAL = {
  id: '00000000-0000-0000-0000-0000000000aa',
  friendlyName: 'YubiKey work',
  transports: ['usb'],
  createdAt: '2026-07-01T00:00:00Z',
  lastUsedAt: null,
}

function status(hasPassword: boolean | undefined) {
  return {
    enrolled: true,
    confirmed: true,
    confirmedAt: '2026-08-01T00:00:00Z',
    lastUsedAt: null,
    remainingBackupCodes: 2,
    ...(hasPassword === undefined ? {} : { hasPassword }),
  }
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

describe('SecuritySettingsPage — an account with no password', () => {
  beforeEach(() => {
    server.use(
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([])),
    )
  })

  it('asks for no password to turn two-factor off, and disables nothing', async () => {
    let body: Record<string, unknown> | null = null
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(status(false))),
      ...stepUpSucceeds(),
      http.delete('/api/users/me/2fa', async ({ request }) => {
        body = (await request.json()) as Record<string, unknown>
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /disable 2fa/i }))

    expect(screen.queryByLabelText(/current password/i)).not.toBeInTheDocument()
    const confirm = screen.getByRole('button', { name: /^disable 2fa$/i })
    expect(confirm).toBeEnabled()

    await user.click(confirm)
    await completeStepUp(user)

    await waitFor(() => expect(body).toMatchObject({ stepUpToken: 'step-up-token' }), SETTLE)
  })

  it('asks for no password to generate new backup codes', async () => {
    let body: Record<string, unknown> | null = null
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(status(false))),
      ...stepUpSucceeds(),
      http.post('/api/users/me/2fa/backup-codes/regenerate', async ({ request }) => {
        body = (await request.json()) as Record<string, unknown>
        return HttpResponse.json({ backupCodes: ['NEW01-AAAAA'] })
      }),
    )
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /generate new codes/i }))

    expect(screen.queryByLabelText(/current password/i)).not.toBeInTheDocument()
    const confirm = screen.getByRole('button', { name: /^continue$/i })
    expect(confirm).toBeEnabled()

    await user.click(confirm)
    await completeStepUp(user)

    expect(await screen.findByText('NEW01-AAAAA', {}, SETTLE)).toBeInTheDocument()
    expect(body).toMatchObject({ stepUpToken: 'step-up-token' })
  })

  it('asks for no password to revoke a security key', async () => {
    let body: Record<string, unknown> | null = null
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(status(false))),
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

    expect(screen.queryByLabelText(/current password/i)).not.toBeInTheDocument()
    const confirm = screen.getByRole('button', { name: /^revoke$/i })
    expect(confirm).toBeEnabled()

    await user.click(confirm)
    await completeStepUp(user)

    await waitFor(() => expect(body).toMatchObject({ stepUpToken: 'step-up-token' }), SETTLE)
  })

  it('still demands the password when the account HAS one', async () => {
    server.use(http.get('/api/users/me/2fa/status', () => HttpResponse.json(status(true))))
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /disable 2fa/i }))

    expect(await screen.findByLabelText(/current password/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^disable 2fa$/i })).toBeDisabled()
  })

  it('demands the password when the server says nothing about it', async () => {
    server.use(http.get('/api/users/me/2fa/status', () => HttpResponse.json(status(undefined))))
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /disable 2fa/i }))

    expect(await screen.findByLabelText(/current password/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /^disable 2fa$/i })).toBeDisabled()
  })
})
