import { screen, waitFor, within } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { render } from '../../../test/render'
import { buildUser } from '../../../test/fixtures'
import { server } from '../../../test/server'
import { answerStepUpCeremony, serveStepUpCeremony } from '../../../test/stepUp'
import { useAuthStore } from '../authStore'
import { SecuritySettingsPage } from '../SecuritySettingsPage'
import { startRegistration } from '@simplewebauthn/browser'

const OPTIONS_JSON = JSON.stringify({
  challenge: 'AAAA',
  rp: { id: 'localhost', name: 'Reeve' },
  user: { id: 'dXNlcjE', name: 'ada', displayName: 'Ada' },
  pubKeyCredParams: [{ type: 'public-key', alg: -7 }],
})

function fakeCredential() {
  return {
    id: 'cred-1',
    rawId: new Uint8Array([1, 2, 3]).buffer,
    type: 'public-key',
    authenticatorAttachment: 'platform',
    getClientExtensionResults: () => ({}),
    response: {
      attestationObject: new Uint8Array([4, 5, 6]).buffer,
      clientDataJSON: new Uint8Array([7, 8, 9]).buffer,
    },
  }
}

const realPublicKeyCredential = (globalThis as Record<string, unknown>).PublicKeyCredential
const realCredentials = (navigator as Navigator & { credentials?: unknown }).credentials

const MOCK_2FA_STATUS = {
  enrolled: false,
  confirmed: false,
  confirmedAt: null,
  lastUsedAt: null,
  remainingBackupCodes: 0,
}

const MINTED_CODES = [
  'A1B2C-D3E4F',
  'G5H6I-J7K8L',
  'M9N0O-P1Q2R',
]

const CREDENTIAL = {
  id: '11111111-1111-1111-1111-111111111111',
  friendlyName: 'Pixel 8',
  transports: ['internal', 'hybrid'],
  createdAt: '2026-08-11T10:00:00Z',
  lastUsedAt: null,
  aaGuid: null,
}

describe('SecuritySettingsPage — passkey enrolment backup codes', () => {
  let createCredential: ReturnType<typeof vi.fn>

  beforeEach(() => {
    useAuthStore.setState({ status: 'authenticated', user: buildUser(['devices.view']) })

    createCredential = vi.fn(async () => fakeCredential())
    Object.defineProperty(globalThis, 'PublicKeyCredential', {
      value: function PublicKeyCredential() {},
      configurable: true,
      writable: true,
    })
    Object.defineProperty(navigator, 'credentials', {
      value: { create: createCredential },
      configurable: true,
      writable: true,
    })
  })

  afterEach(() => {
    Object.defineProperty(globalThis, 'PublicKeyCredential', {
      value: realPublicKeyCredential,
      configurable: true,
      writable: true,
    })
    Object.defineProperty(navigator, 'credentials', {
      value: realCredentials,
      configurable: true,
      writable: true,
    })
  })

  it('drives the real platform-authenticator call', async () => {
    await enrollPasskey({ ...CREDENTIAL, backupCodes: MINTED_CODES })

    expect(createCredential).toHaveBeenCalledTimes(1)
    expect(startRegistration).not.toBe(undefined)
  })

  const SETTLE = { timeout: 8000 }

  async function enrollPasskey(finishBody: unknown) {
    server.use(
      http.get('/api/users/me/2fa/status', () => HttpResponse.json(MOCK_2FA_STATUS)),
      http.get('/api/users/me/2fa/webauthn/credentials', () => HttpResponse.json([])),
      http.post('/api/users/me/2fa/webauthn/begin-enrollment', () =>
        HttpResponse.json({ challengeToken: 'tok', optionsJson: OPTIONS_JSON }),
      ),
      http.post('/api/users/me/2fa/webauthn/finish-enrollment', () =>
        HttpResponse.json(finishBody),
      ),
    )
    serveStepUpCeremony()

    const user = setupUser()
    render(<SecuritySettingsPage />)
    await user.click(await screen.findByRole('tab', { name: /security keys/i }))
    await user.click(await screen.findByRole('button', { name: /add security key/i }))

    await answerStepUpCeremony(user)

    const addDialog = await screen.findByRole('dialog', {}, SETTLE)
    await user.type(within(addDialog).getByLabelText(/friendly name/i), 'Pixel 8')
    await user.click(within(addDialog).getByRole('button', { name: /add security key/i }))

    await waitFor(() => {
      if (screen.queryByText(/give your security key a label/i)) {
        const alerts = screen.queryAllByRole('alert').map((a) => a.textContent?.trim())
        throw new Error(
          `the add-passkey dialog never closed, so the enrolment did not succeed. `
          + `Alerts on screen: ${alerts.length ? JSON.stringify(alerts) : '(none)'}. `
          + `navigator.credentials.create calls: ${createCredential.mock.calls.length}`,
        )
      }
    }, SETTLE)
    return user
  }

  it('shows every minted backup code after the first passkey is registered', async () => {
    await enrollPasskey({ ...CREDENTIAL, backupCodes: MINTED_CODES })

    expect(await screen.findByText(/save your backup codes/i, {}, SETTLE)).toBeInTheDocument()

    for (const code of MINTED_CODES) {
      expect(screen.getByText(code)).toBeInTheDocument()
    }

    expect(screen.getByText(/shown\s+only once/i)).toBeInTheDocument()
  })

  it('will not let the sheet be dismissed until the codes are acknowledged', async () => {
    const user = await enrollPasskey({ ...CREDENTIAL, backupCodes: MINTED_CODES })

    const sheet = await screen.findByRole('dialog', { name: /save your backup codes/i }, SETTLE)
    const done = within(sheet).getByRole('button', { name: /done/i })
    expect(done).toBeDisabled()

    await user.click(within(sheet).getByRole('checkbox'))
    expect(done).toBeEnabled()

    await user.click(done)
    await waitFor(
      () => expect(screen.queryByText(/save your backup codes/i)).not.toBeInTheDocument(),
      SETTLE,
    )
  })

  it('shows NO sheet when the enrolment minted nothing because codes already exist', async () => {
    await enrollPasskey({ ...CREDENTIAL, backupCodes: [] })

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(screen.queryByText(/save your backup codes/i)).not.toBeInTheDocument()
  })
})
