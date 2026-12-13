import { screen } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { beforeAll, describe, expect, it } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'

beforeAll(async () => {
  await warmUpRoute(
    { path: '/app/dashboard', status: 'anonymous', user: null },
    (wait) => screen.findByRole('heading', { name: /sign in to reeve/i }, wait),
  )
})

describe('auth routing', () => {
  it('redirects anonymous users to the login page', async () => {
    await renderApp({ path: '/app/dashboard', status: 'anonymous', user: null })

    expect(await screen.findByRole('heading', { name: /sign in to reeve/i })).toBeInTheDocument()
  })

  it('redirects pending bootstrap users to the password change flow', async () => {
    await renderApp({
      path: '/app/dashboard',
      status: 'pending-password-change',
      user: null,
    })

    expect(await screen.findByText(/choose your own password/i)).toBeInTheDocument()
  })

  it('completes the forced password change flow', async () => {
    const user = setupUser()
    await renderApp({
      path: '/change-password',
      status: 'pending-password-change',
      user: null,
    })

    await user.type(await screen.findByLabelText(/current password/i), 'bootstrap')
    await user.type(screen.getByLabelText(/^new password/i), 'NewSecurePassword!1')
    await user.type(screen.getByLabelText(/confirm new password/i), 'NewSecurePassword!1')
    await user.click(screen.getByRole('button', { name: /change password and continue/i }))

    expect(await screen.findByRole('heading', { level: 1, name: /^Good (morning|afternoon|evening|night)$/ })).toBeInTheDocument()
  })

  it('renders configured oidc providers on the login screen', async () => {
    await renderApp({ path: '/login', status: 'anonymous', user: null })

    expect(await screen.findByRole('heading', { name: /sign in to reeve/i })).toBeInTheDocument()
    expect(await screen.findByRole('button', { name: /authentik/i })).toBeInTheDocument()
  })

  it('completes the oidc callback and establishes a session', async () => {
    await renderApp({ path: '/oidc/callback?code=demo-code&state=oidc-state', status: 'anonymous', user: null })

    expect(await screen.findByRole('heading', { level: 1, name: /^Good (morning|afternoon|evening|night)$/ })).toBeInTheDocument()
  })
})
