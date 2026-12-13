import { screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../../test/userEvent'
import { beforeAll, describe, expect, it } from 'vitest'
import { renderApp, warmUpRoute } from '../../../test/render'
import { server } from '../../../test/server'

beforeAll(async () => {
  await warmUpRoute(
    { path: '/login', status: 'anonymous' },
    (wait) => screen.findByRole('button', { name: /^sign in$/i }, wait),
  )
})

const CHALLENGE_TOKEN = 'test-challenge-token-abc123'

describe('LoginPage — WebAuthn and method chooser', () => {
  it('renders method chooser radio group when multiple methods are available', async () => {
    const user = setupUser()
    server.use(
      http.post('/api/auth/login', () =>
        HttpResponse.json({
          requiresPasswordChange: false,
          requires2Fa: true,
          challengeToken: CHALLENGE_TOKEN,
          user: null,
          availableMethods: ['totp', 'webauthn', 'backup_code'],
        }),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    await user.type(await screen.findByLabelText(/password/i), 'mypassword')
    await user.click(screen.getByRole('button', { name: /^sign in$/i }))

    expect(await screen.findByText(/choose how to verify your identity/i)).toBeInTheDocument()
    expect(screen.getByRole('radio', { name: /authenticate with security key/i })).toBeInTheDocument()
    expect(screen.getByRole('radio', { name: /use authenticator app code/i })).toBeInTheDocument()
    expect(screen.getByRole('radio', { name: /use a backup code/i })).toBeInTheDocument()
  })

  it('chooser shows only totp and backup_code when webauthn is not in available methods', async () => {
    const user = setupUser()
    server.use(
      http.post('/api/auth/login', () =>
        HttpResponse.json({
          requiresPasswordChange: false,
          requires2Fa: true,
          challengeToken: CHALLENGE_TOKEN,
          user: null,
          availableMethods: ['totp', 'backup_code'],
        }),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    await user.type(await screen.findByLabelText(/password/i), 'mypassword')
    await user.click(screen.getByRole('button', { name: /^sign in$/i }))

    expect(await screen.findByText(/two-factor authentication/i)).toBeInTheDocument()
  })

  it('skips chooser and goes directly to TOTP when only one method is present', async () => {
    const user = setupUser()
    server.use(
      http.post('/api/auth/login', () =>
        HttpResponse.json({
          requiresPasswordChange: false,
          requires2Fa: true,
          challengeToken: CHALLENGE_TOKEN,
          user: null,
          availableMethods: ['totp'],
        }),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    await user.type(await screen.findByLabelText(/password/i), 'mypassword')
    await user.click(screen.getByRole('button', { name: /^sign in$/i }))

    expect(await screen.findByLabelText(/authenticator code/i)).toBeInTheDocument()
    expect(screen.queryByText(/choose how to verify/i)).not.toBeInTheDocument()
  })

  it('selecting TOTP in chooser and clicking Continue shows TOTP input form', async () => {
    const user = setupUser()
    server.use(
      http.post('/api/auth/login', () =>
        HttpResponse.json({
          requiresPasswordChange: false,
          requires2Fa: true,
          challengeToken: CHALLENGE_TOKEN,
          user: null,
          availableMethods: ['totp', 'webauthn', 'backup_code'],
        }),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    await user.type(await screen.findByLabelText(/password/i), 'mypassword')
    await user.click(screen.getByRole('button', { name: /^sign in$/i }))

    await screen.findByText(/choose how to verify your identity/i)

    await user.click(screen.getByRole('radio', { name: /use authenticator app code/i }))
    await user.click(screen.getByRole('button', { name: /continue/i }))

    expect(await screen.findByLabelText(/authenticator code/i)).toBeInTheDocument()
    expect(screen.queryByText(/choose how to verify/i)).not.toBeInTheDocument()
  })

  it('selecting backup_code in chooser and clicking Continue shows backup code input', async () => {
    const user = setupUser()
    server.use(
      http.post('/api/auth/login', () =>
        HttpResponse.json({
          requiresPasswordChange: false,
          requires2Fa: true,
          challengeToken: CHALLENGE_TOKEN,
          user: null,
          availableMethods: ['totp', 'webauthn', 'backup_code'],
        }),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    await user.type(await screen.findByLabelText(/password/i), 'mypassword')
    await user.click(screen.getByRole('button', { name: /^sign in$/i }))

    await screen.findByText(/choose how to verify your identity/i)

    await user.click(screen.getByRole('radio', { name: /use a backup code/i }))
    await user.click(screen.getByRole('button', { name: /continue/i }))

    expect(await screen.findByLabelText(/backup code/i)).toBeInTheDocument()
  })

  it('"Back" button in chooser returns to the login form', async () => {
    const user = setupUser()
    server.use(
      http.post('/api/auth/login', () =>
        HttpResponse.json({
          requiresPasswordChange: false,
          requires2Fa: true,
          challengeToken: CHALLENGE_TOKEN,
          user: null,
          availableMethods: ['totp', 'webauthn', 'backup_code'],
        }),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    await user.type(await screen.findByLabelText(/password/i), 'mypassword')
    await user.click(screen.getByRole('button', { name: /^sign in$/i }))

    await screen.findByText(/choose how to verify your identity/i)
    await user.click(screen.getByRole('button', { name: /^back$/i }))

    expect(await screen.findByRole('button', { name: /^sign in$/i })).toBeInTheDocument()
    expect(screen.queryByText(/choose how to verify/i)).not.toBeInTheDocument()
  })

  it('skips chooser and shows security key screen directly when webauthn is the only method', async () => {
    const user = setupUser()

    server.use(
      http.post('/api/auth/login', () =>
        HttpResponse.json({
          requiresPasswordChange: false,
          requires2Fa: true,
          challengeToken: CHALLENGE_TOKEN,
          user: null,
          availableMethods: ['webauthn'],
        }),
      ),
      http.post('/api/auth/2fa/webauthn/begin-assertion', () =>
        new Promise(() => {
        }),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    await user.type(await screen.findByLabelText(/password/i), 'mypassword')
    await user.click(screen.getByRole('button', { name: /^sign in$/i }))

    expect(await screen.findByText(/two-factor authentication/i)).toBeInTheDocument()
    expect(screen.queryByText(/choose how to verify your identity/i)).not.toBeInTheDocument()
  })

  it('shows webauthn mode UI when webauthn is selected from chooser and Continue is clicked', async () => {
    const user = setupUser()

    server.use(
      http.post('/api/auth/login', () =>
        HttpResponse.json({
          requiresPasswordChange: false,
          requires2Fa: true,
          challengeToken: CHALLENGE_TOKEN,
          user: null,
          availableMethods: ['totp', 'webauthn', 'backup_code'],
        }),
      ),
      http.post('/api/auth/2fa/webauthn/begin-assertion', () =>
        new Promise(() => {
        }),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    await user.type(await screen.findByLabelText(/password/i), 'mypassword')
    await user.click(screen.getByRole('button', { name: /^sign in$/i }))

    await screen.findByText(/choose how to verify your identity/i)
    await user.click(screen.getByRole('radio', { name: /authenticate with security key/i }))
    await user.click(screen.getByRole('button', { name: /continue/i }))

    expect(await screen.findByText(/use your security key to sign in/i)).toBeInTheDocument()
    expect(screen.queryByText(/choose how to verify/i)).not.toBeInTheDocument()
  })

  it('shows webauthn-specific UI with security key instructions', async () => {
    const user = setupUser()

    server.use(
      http.post('/api/auth/login', () =>
        HttpResponse.json({
          requiresPasswordChange: false,
          requires2Fa: true,
          challengeToken: CHALLENGE_TOKEN,
          user: null,
          availableMethods: ['totp', 'webauthn', 'backup_code'],
        }),
      ),
      http.post('/api/auth/2fa/webauthn/begin-assertion', () =>
        new Promise(() => {
        }),
      ),
    )

    await renderApp({ path: '/login', status: 'anonymous' })

    await user.type(await screen.findByLabelText(/password/i), 'mypassword')
    await user.click(screen.getByRole('button', { name: /^sign in$/i }))

    await screen.findByText(/choose how to verify your identity/i)
    await user.click(screen.getByRole('radio', { name: /authenticate with security key/i }))
    await user.click(screen.getByRole('button', { name: /continue/i }))

    expect(await screen.findByText(/follow the browser prompt/i)).toBeInTheDocument()
  })
})
