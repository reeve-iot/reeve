import { screen, waitFor } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { setupUser } from '../../test/userEvent'
import { beforeAll, describe, expect, it } from 'vitest'
import { renderApp, warmUpRoute } from '../../test/render'
import { server } from '../../test/server'
import { useAuthStore } from './authStore'

beforeAll(async () => {
  await warmUpRoute(
    { path: '/change-password', status: 'pending-password-change' },
    (wait) => screen.findByText(/choose your own password/i, {}, wait),
  )
})

describe('ChangePasswordPage', () => {
  it('renders the change password form', async () => {
    await renderApp({ path: '/change-password', status: 'pending-password-change' })

    expect(await screen.findByText(/choose your own password/i)).toBeInTheDocument()
    expect(screen.getByLabelText('Current password')).toBeInTheDocument()
    expect(screen.getByLabelText('New password')).toBeInTheDocument()
    expect(screen.getByLabelText('Confirm new password')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /change password and continue/i })).toBeInTheDocument()
  })

  it('shows validation error when passwords do not match', async () => {
    const user = setupUser()
    await renderApp({ path: '/change-password', status: 'pending-password-change' })

    await user.type(await screen.findByLabelText('New password'), 'newpass123')
    await user.type(screen.getByLabelText('Confirm new password'), 'differentpass')
    await user.click(screen.getByRole('button', { name: /change password and continue/i }))

    expect(await screen.findByText(/the new password confirmation does not match/i)).toBeInTheDocument()
  })

  it('shows validation error when new password is empty', async () => {
    const user = setupUser()
    await renderApp({ path: '/change-password', status: 'pending-password-change' })

    await user.type(await screen.findByLabelText('Current password'), 'currentpass')
    await user.click(screen.getByRole('button', { name: /change password and continue/i }))

    expect(await screen.findByText(/enter a new password before continuing/i)).toBeInTheDocument()
  })

  it('shows API error when password change fails', async () => {
    const user = setupUser()
    server.use(
      http.post('/api/auth/change-bootstrap-password', () =>
        HttpResponse.json(
          { title: 'Bad Request', detail: 'Password does not meet complexity requirements.', status: 400 },
          { status: 400 },
        ),
      ),
    )

    await renderApp({ path: '/change-password', status: 'pending-password-change' })

    await user.type(await screen.findByLabelText('Current password'), 'currentpass')
    await user.type(screen.getByLabelText('New password'), 'weak')
    await user.type(screen.getByLabelText('Confirm new password'), 'weak')
    await user.click(screen.getByRole('button', { name: /change password and continue/i }))

    expect(await screen.findByText(/password update failed/i)).toBeInTheDocument()
  })

  it('keeps the forced change open and shows the refusal when the current password is mistyped', async () => {
    const user = setupUser()
    server.use(
      http.post('/api/auth/change-bootstrap-password', () =>
        HttpResponse.json({ title: 'Unauthorized', detail: 'Invalid credentials', status: 401 }, { status: 401 }),
      ),
    )

    await renderApp({ path: '/change-password', status: 'pending-password-change' })

    await user.type(await screen.findByLabelText('Current password'), 'mistyped')
    await user.type(screen.getByLabelText('New password'), 'a-new-password')
    await user.type(screen.getByLabelText('Confirm new password'), 'a-new-password')
    await user.click(screen.getByRole('button', { name: /change password and continue/i }))

    expect(await screen.findByText(/password update failed/i)).toBeInTheDocument()
    expect(useAuthStore.getState().status).toBe('pending-password-change')
  })

  it('ends the pending change when the password-change token is no longer valid', async () => {
    const user = setupUser()
    server.use(
      http.post('/api/auth/change-bootstrap-password', () =>
        HttpResponse.json({ title: 'Unauthorized', detail: 'Unauthenticated', status: 401 }, { status: 401 }),
      ),
    )

    await renderApp({ path: '/change-password', status: 'pending-password-change' })

    await user.type(await screen.findByLabelText('Current password'), 'currentpass')
    await user.type(screen.getByLabelText('New password'), 'a-new-password')
    await user.type(screen.getByLabelText('Confirm new password'), 'a-new-password')
    await user.click(screen.getByRole('button', { name: /change password and continue/i }))

    await waitFor(() => expect(useAuthStore.getState().status).toBe('anonymous'))
  })
})
