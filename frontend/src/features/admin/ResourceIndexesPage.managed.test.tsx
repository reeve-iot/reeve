import { screen } from '@testing-library/react'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { server } from '../../test/server'
import { featureKeys } from '../../contracts/featureKeys'
import { buildUser } from '../../test/fixtures'
import type { ResourceIndex } from '../../contracts/generated/dashboards'
import { useAuthStore } from '../auth/authStore'
import { ResourceIndexesPage } from './ResourceIndexesPage'

const index: ResourceIndex = {
  id: '11111111-1111-4111-8111-111111111111',
  name: 'Acme Library',
  url: 'https://github.com/acme/index/raw/master/index.json',
  branch: 'master',
  priority: 10,
  enabled: true,
  entryCount: 3,
  lastSyncedAtUtc: '2026-05-31T08:00:00Z',
  createdByUserId: '22222222-2222-4222-8222-222222222222',
  createdAtUtc: '2026-05-01T00:00:00Z',
}

function signIn(managedFeatures: string[]) {
  useAuthStore.setState({
    status: 'authenticated',
    user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures }),
  })
  server.use(
    http.get('/api/resource-indexes', () => HttpResponse.json([index])),
    http.get('/api/repository-credentials', () => HttpResponse.json([])),
  )
}

describe('ResourceIndexesPage - managed by the deployment', () => {
  it('shows the notice and the list but offers no way to change an index, keeping Sync now', async () => {
    signIn([featureKeys.indexes])
    render(<ResourceIndexesPage />)

    expect(await screen.findByText('Acme Library')).toBeInTheDocument()
    expect(screen.getByText(/managed by the deployment configuration/i)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /add index/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^edit$/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^delete$/i })).not.toBeInTheDocument()
    expect(screen.getByRole('switch')).toBeDisabled()
    expect(screen.getByRole('button', { name: /sync now/i })).toBeEnabled()
  })

  it('stays editable and shows no notice when the feature is not managed', async () => {
    signIn([])
    render(<ResourceIndexesPage />)

    expect(await screen.findByText('Acme Library')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /add index/i })).toBeEnabled()
    expect(screen.getByRole('button', { name: /^edit$/i })).toBeEnabled()
    expect(screen.queryByText(/managed by the deployment configuration/i)).not.toBeInTheDocument()
  })
})
