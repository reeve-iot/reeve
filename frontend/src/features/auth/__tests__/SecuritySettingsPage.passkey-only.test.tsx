import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../../test/userEvent'
import { beforeEach, describe, expect, it } from 'vitest'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { SecuritySettingsPage } from '../SecuritySettingsPage'

const PASSKEY_ONLY_STATUS = {
  enrolled: false,
  confirmed: false,
  confirmedAt: null,
  lastUsedAt: null,
  remainingBackupCodes: 2,
  twoFactorEnabled: true,
  activePasskeys: 1,
}

const CREDENTIAL = {
  id: '00000000-0000-0000-0000-0000000000aa',
  friendlyName: 'Pixel 8',
  transports: ['internal'],
  createdAt: '2026-08-13T11:40:00Z',
  lastUsedAt: null,
}

function serveStatus(status: Record<string, unknown>) {
  server.use(
    http.get('/api/users/me/2fa/status', () => HttpResponse.json(status)),
    http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([CREDENTIAL])),
  )
}

async function openAuthenticatorTab() {
  const user = setupUser()
  render(<SecuritySettingsPage />)
  await waitFor(() => expect(screen.getByRole('tab', { name: /security keys/i }))
    .toHaveAttribute('aria-selected', 'true'))
  await user.click(screen.getByRole('tab', { name: /authenticator app/i }))
  return user
}

describe('SecuritySettingsPage — an account protected by a passkey and nothing else', () => {
  beforeEach(() => serveStatus(PASSKEY_ONLY_STATUS))

  it('does not tell a passkey-protected account that two-factor is off', async () => {
    await openAuthenticatorTab()

    expect(await screen.findByText(/two-factor sign-in is on, protected by a security key/i))
      .toBeInTheDocument()
    expect(screen.queryByText(/two-factor sign-in is off/i)).not.toBeInTheDocument()
  })

  it('states what protects the account outside the tabs, not inside the TOTP one', async () => {
    const user = setupUser()
    render(<SecuritySettingsPage />)
    await screen.findByRole('tab', { name: /change password/i })
    await user.click(screen.getByRole('tab', { name: /change password/i }))

    expect(await screen.findByText(/protected by a security key/i)).toBeInTheDocument()
    expect(await screen.findByText(/2 backup codes? left/i)).toBeInTheDocument()
  })

  it('lets the TOTP tab speak only about the authenticator app', async () => {
    await openAuthenticatorTab()

    expect(await screen.findByText(/no authenticator app is set up/i)).toBeInTheDocument()
    expect(screen.getAllByText(/protected by a security key/i)).toHaveLength(1)
  })

  it('shows a passkey-protected account its backup code count', async () => {
    await openAuthenticatorTab()

    expect(await screen.findByText(/2 backup codes? left/i)).toBeInTheDocument()
  })

  it('lets a passkey-protected account regenerate its codes', async () => {
    await openAuthenticatorTab()

    expect(await screen.findByRole('button', { name: /generate new codes/i })).toBeEnabled()
  })

  it('warns a passkey-protected account that has spent every code', async () => {
    serveStatus({ ...PASSKEY_ONLY_STATUS, remainingBackupCodes: 0 })
    await openAuthenticatorTab()

    const spent = await screen.findByText(/every backup code has been used/i)
    expect(spent.closest('.MuiAlert-root')!.className).not.toMatch(/colorSuccess/)
  })

  it('lands a passkey-only account on the tab that reflects its account', async () => {
    render(<SecuritySettingsPage />)

    await waitFor(() => expect(screen.getByRole('tab', { name: /security keys/i }))
      .toHaveAttribute('aria-selected', 'true'))
  })

  it('still offers an authenticator app, demoted', async () => {
    await openAuthenticatorTab()

    const button = await screen.findByRole('button', { name: /add an authenticator app/i })
    expect(button).toBeInTheDocument()
    expect(button.className).not.toMatch(/containedPrimary/)
  })

  it('does not offer to disable a TOTP enrolment the account does not have', async () => {
    await openAuthenticatorTab()
    await screen.findByRole('button', { name: /add an authenticator app/i })

    expect(screen.queryByRole('button', { name: /disable 2fa/i })).not.toBeInTheDocument()
  })
})

describe('SecuritySettingsPage — the states the re-key must not disturb', () => {
  it('keeps a TOTP-confirmed account on the authenticator tab', async () => {
    serveStatus({
      enrolled: true, confirmed: true, confirmedAt: '2026-08-01T00:00:00Z',
      lastUsedAt: null, remainingBackupCodes: 10, twoFactorEnabled: true, activePasskeys: 1,
    })
    render(<SecuritySettingsPage />)

    expect(await screen.findByRole('tab', { name: /authenticator app/i }))
      .toHaveAttribute('aria-selected', 'true')
    expect(await screen.findByText(/an authenticator app is set up/i)).toBeInTheDocument()
    expect(await screen.findByText(/protected by a security key and an authenticator app/i))
      .toBeInTheDocument()
  })

  it('still treats a confirmed TOTP account as protected when the backend is too old to say so', async () => {
    serveStatus({
      enrolled: true, confirmed: true, confirmedAt: '2026-08-01T00:00:00Z',
      lastUsedAt: null, remainingBackupCodes: 4,
    })
    render(<SecuritySettingsPage />)

    expect(await screen.findByText(/protected by an authenticator app/i)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /generate new codes/i })).toBeEnabled()
    expect(screen.queryByText(/two-factor sign-in is off/i)).not.toBeInTheDocument()
  })

  it('still tells an unprotected account that its password alone signs it in', async () => {
    serveStatus({
      enrolled: false, confirmed: false, confirmedAt: null, lastUsedAt: null,
      remainingBackupCodes: 0, twoFactorEnabled: false, activePasskeys: 0,
    })
    render(<SecuritySettingsPage />)

    expect(await screen.findByText(/two-factor sign-in is off\. your password alone signs you in/i))
      .toBeInTheDocument()
    expect(screen.getByRole('button', { name: /enroll 2fa/i })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /generate new codes/i })).not.toBeInTheDocument()
  })
})
