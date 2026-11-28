import { screen } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { TokensPage } from './TokensPage'

async function openCreateDialog(codes?: string[]) {
  server.use(http.get('/api/users/me/tokens', () => HttpResponse.json([])))
  if (codes) {
    server.use(http.get('/api/users/me/tokens/permissions', () => HttpResponse.json(codes)))
  }
  const user = setupUser()
  render(<TokensPage />)
  await user.click(await screen.findByRole('button', { name: /create token/i }, { timeout: 5000 }))
  await user.click(screen.getByLabelText(/full access/i))
  return user
}

describe('TokensPage — the permission picker', () => {
  it('offers exactly the permissions the server says a token may carry', async () => {
    await openCreateDialog(['audit.view', 'devices.view', 'users.manage'])

    expect(await screen.findByLabelText('audit.view')).toBeInTheDocument()
    expect(screen.getByLabelText('devices.view')).toBeInTheDocument()
    expect(screen.getByLabelText('users.manage')).toBeInTheDocument()
  })

  it('offers nothing the server left out of that list', async () => {
    await openCreateDialog(['devices.view'])

    expect(await screen.findByLabelText('devices.view')).toBeInTheDocument()
    expect(screen.queryByLabelText('users.manage')).not.toBeInTheDocument()
    expect(screen.queryByLabelText('devices.control')).not.toBeInTheDocument()
  })

  it('groups the codes it is given by their first segment', async () => {
    await openCreateDialog(['devices.control', 'devices.view', 'notifications.send'])

    expect(await screen.findByText('Devices')).toBeInTheDocument()
    expect(screen.getByText('Notifications')).toBeInTheDocument()
  })

  it('says so when the list cannot be loaded, rather than showing an empty picker', async () => {
    server.use(
      http.get('/api/users/me/tokens/permissions', () => new HttpResponse(null, { status: 500 })),
    )
    await openCreateDialog()

    expect(
      await screen.findByText(/couldn't load the list of permissions/i, undefined, { timeout: 5000 }),
    ).toBeInTheDocument()
  })
})
