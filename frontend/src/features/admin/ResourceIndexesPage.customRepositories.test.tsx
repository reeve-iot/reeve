import { screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { buildUser } from '../../test/fixtures'
import { useAuthStore } from '../auth/authStore'
import { ResourceIndexesPage } from './ResourceIndexesPage'

function signIn(customRepositories: boolean) {
  useAuthStore.setState({
    status: 'authenticated',
    user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], customRepositories }),
  })
  server.use(
    http.get('/api/resource-indexes', () => HttpResponse.json([])),
    http.get('/api/repository-credentials', () =>
      HttpResponse.json([
        {
          id: '55555555-5555-4555-8555-555555555555',
          host: 'github.com',
          label: 'Acme token',
          createdByUserId: '22222222-2222-4222-8222-222222222222',
          createdAtUtc: '2026-05-01T00:00:00Z',
        },
      ]),
    ),
  )
}

describe('ResourceIndexesPage - repository credentials and the CustomRepositories switch', () => {
  it('lists the credentials but disables adding and deleting with the notice while the switch is off', async () => {
    signIn(false)
    try {
      render(<ResourceIndexesPage />)

      expect(await screen.findByText('Acme token')).toBeInTheDocument()
      expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
      expect(screen.getByRole('button', { name: /add credential/i })).toBeDisabled()
      expect(screen.getByRole('button', { name: /delete credential/i })).toBeDisabled()
    } finally {
      useAuthStore.setState({ status: 'unknown', user: null })
    }
  })

  it('offers adding and deleting and no notice while the switch is on', async () => {
    signIn(true)
    try {
      render(<ResourceIndexesPage />)

      expect(await screen.findByText('Acme token')).toBeInTheDocument()
      expect(screen.queryByText('Switched off by the deployment', { selector: 'p' })).not.toBeInTheDocument()
      expect(screen.getByRole('button', { name: /add credential/i })).toBeEnabled()
      expect(screen.getByRole('button', { name: /delete credential/i })).toBeEnabled()
    } finally {
      useAuthStore.setState({ status: 'unknown', user: null })
    }
  })
})
