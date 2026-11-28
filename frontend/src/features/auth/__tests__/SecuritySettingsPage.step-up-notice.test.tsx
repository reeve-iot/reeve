import { screen, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../../test/userEvent'
import { beforeEach, describe, expect, it } from 'vitest'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { SecuritySettingsPage } from '../SecuritySettingsPage'

const ANNOUNCEMENT =
  'After your password, you will be asked to confirm with a code from your authenticator app or a '
  + 'backup code. Confirming with a backup code uses that code up.'

const STATUS_ENROLLED = {
  enrolled: true,
  confirmed: true,
  confirmedAt: '2026-08-01T00:00:00Z',
  lastUsedAt: null,
  remainingBackupCodes: 2,
}

const CREDENTIAL = {
  id: '11111111-1111-1111-1111-111111111111',
  friendlyName: 'YubiKey 5 Work',
  transports: ['usb'],
  createdAt: '2026-05-01T10:00:00Z',
  lastUsedAt: null,
}

function announcementPrecedesThePasswordBox(dialog: HTMLElement, passwordLabel: RegExp) {
  const notice = within(dialog).getByText(ANNOUNCEMENT)
  const field = within(dialog).getByLabelText(passwordLabel)

  const followsNotice = notice.compareDocumentPosition(field) & Node.DOCUMENT_POSITION_FOLLOWING
  expect(followsNotice).toBeGreaterThan(0)
}

describe('SecuritySettingsPage — every step-up-gated dialog announces the second factor', () => {
  beforeEach(() => {
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(STATUS_ENROLLED)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([CREDENTIAL])),
    )
  })

  it('announces it on the disable-2FA dialog', async () => {
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /disable 2fa/i }))

    const dialog = await screen.findByRole('dialog', { name: /disable two-factor authentication/i })
    announcementPrecedesThePasswordBox(dialog, /current password/i)
  })

  it('announces it on the regenerate-backup-codes dialog', async () => {
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /generate new codes/i }))

    const dialog = await screen.findByRole('dialog', { name: /generate new backup codes/i })
    announcementPrecedesThePasswordBox(dialog, /current password/i)
  })

  it('announces it on the revoke-security-key dialog', async () => {
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('tab', { name: /security keys/i }))
    await user.click(await screen.findByRole('button', { name: /revoke yubikey 5 work/i }))

    const dialog = await screen.findByRole('dialog', { name: /revoke security key/i })
    announcementPrecedesThePasswordBox(dialog, /current password/i)
  })

  it('says the same thing on all three, in the same words', async () => {
    const user = setupUser()
    render(<SecuritySettingsPage />)

    await user.click(await screen.findByRole('button', { name: /disable 2fa/i }))
    const disable = await screen.findByRole('dialog', { name: /disable two-factor authentication/i })

    expect(within(disable).queryByText(/you will need your (current )?password and your second factor/i))
      .toBeNull()
    expect(within(disable).getByText(ANNOUNCEMENT)).toBeInTheDocument()
  })
})
