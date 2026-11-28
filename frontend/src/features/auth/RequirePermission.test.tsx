import { screen } from '@testing-library/react'
import { Route, Routes } from 'react-router-dom'
import { describe, expect, it } from 'vitest'
import { buildUser } from '../../test/fixtures'
import { render } from '../../test/render'
import { useAuthStore } from './authStore'
import { RequirePermission } from './RequirePermission'

function renderGuarded(permissions: string[]) {
  useAuthStore.setState({ user: buildUser(permissions), status: 'authenticated' })
  render(
    <Routes>
      <Route
        path="/"
        element={
          <RequirePermission anyOf={['integrations.manage', 'devices.manage']} redirectTo="/fallback">
            <p>Guarded page</p>
          </RequirePermission>
        }
      />
      <Route path="/fallback" element={<p>Fallback page</p>} />
    </Routes>,
  )
}

describe('RequirePermission', () => {
  it('renders the page for a user who holds one of the permissions', () => {
    renderGuarded(['devices.manage'])

    expect(screen.getByText('Guarded page')).toBeInTheDocument()
  })

  it('sends a user who holds none of them to the fallback instead of the page', () => {
    renderGuarded(['devices.view', 'devices.control'])

    expect(screen.queryByText('Guarded page')).not.toBeInTheDocument()
    expect(screen.getByText('Fallback page')).toBeInTheDocument()
  })
})
