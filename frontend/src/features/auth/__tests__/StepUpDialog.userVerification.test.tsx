import { screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { render } from '../../../test/render'
import { server } from '../../../test/server'
import { StepUpDialog } from '../StepUpDialog'

const realPublicKeyCredential = (globalThis as Record<string, unknown>).PublicKeyCredential
const realCredentials = (navigator as Navigator & { credentials?: unknown }).credentials

const ASSERTION_OPTIONS_JSON = JSON.stringify({
  challenge: 'AAAA',
  rpId: 'localhost',
  allowCredentials: [{ id: 'Y3JlZC0x', type: 'public-key' }],
  userVerification: 'required',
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

describe('StepUpDialog · a locked device', () => {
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

  afterEach(() => {
    Object.defineProperty(globalThis, 'PublicKeyCredential', {
      value: realPublicKeyCredential, configurable: true, writable: true,
    })
    Object.defineProperty(navigator, 'credentials', {
      value: realCredentials, configurable: true, writable: true,
    })
  })

  function serveUnverifiedAssertion() {
    server.use(
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json({ challengeToken: 'tok', availableMethods: ['webauthn', 'backup_code'] })),
      http.post('/api/users/me/step-up/webauthn/begin-assertion', () =>
        HttpResponse.json({ challengeToken: 'tok', optionsJson: ASSERTION_OPTIONS_JSON })),
      http.post('/api/users/me/step-up/webauthn/verify-assertion', () =>
        HttpResponse.json(
          { status: 400, detail: 'user_verification_required' },
          { status: 400 },
        )),
    )
  }

  it('says the DEVICE did not check who was holding it, and how to fix that', async () => {
    serveUnverifiedAssertion()
    const onConfirmed = vi.fn()
    const user = setupUser()

    render(<StepUpDialog open purpose="disable_2fa" onConfirmed={onConfirmed} onCancel={vi.fn()} />)

    await user.click(await screen.findByRole('button', { name: /passkey/i }))

    expect(await screen.findByText(/didn't check it was you/i, {}, SETTLE)).toBeInTheDocument()
    expect(screen.getByText(/fingerprint, face or screen lock/i)).toBeInTheDocument()
    expect(onConfirmed).not.toHaveBeenCalled()
  })

  it('does not put the wire token on screen', async () => {
    serveUnverifiedAssertion()
    const user = setupUser()

    render(<StepUpDialog open purpose="disable_2fa" onConfirmed={vi.fn()} onCancel={vi.fn()} />)

    await user.click(await screen.findByRole('button', { name: /passkey/i }))
    await screen.findByText(/didn't check it was you/i, {}, SETTLE)

    expect(screen.queryByText(/user_verification_required/)).not.toBeInTheDocument()
  })

  it('leaves the challenge alive so the retry is a real one', async () => {
    serveUnverifiedAssertion()
    const user = setupUser()

    render(<StepUpDialog open purpose="disable_2fa" onConfirmed={vi.fn()} onCancel={vi.fn()} />)

    await user.click(await screen.findByRole('button', { name: /passkey/i }))
    await screen.findByText(/didn't check it was you/i, {}, SETTLE)

    expect(screen.getByRole('button', { name: /passkey/i })).toBeEnabled()
    expect(screen.getByLabelText(/^backup code$/i)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /start over/i })).not.toBeInTheDocument()
  })

  it('still reports an ordinary refusal generically', async () => {
    server.use(
      http.post('/api/users/me/step-up/begin', () =>
        HttpResponse.json({ challengeToken: 'tok', availableMethods: ['webauthn'] })),
      http.post('/api/users/me/step-up/webauthn/begin-assertion', () =>
        HttpResponse.json({ challengeToken: 'tok', optionsJson: ASSERTION_OPTIONS_JSON })),
      http.post('/api/users/me/step-up/webauthn/verify-assertion', () =>
        HttpResponse.json({ status: 401, detail: 'expired_challenge' }, { status: 401 })),
    )
    const user = setupUser()

    render(<StepUpDialog open purpose="disable_2fa" onConfirmed={vi.fn()} onCancel={vi.fn()} />)

    await user.click(await screen.findByRole('button', { name: /passkey/i }))

    expect(await screen.findByText(/was not accepted/i, {}, SETTLE)).toBeInTheDocument()
    expect(screen.queryByText(/didn't check it was you/i)).not.toBeInTheDocument()
  })
})
