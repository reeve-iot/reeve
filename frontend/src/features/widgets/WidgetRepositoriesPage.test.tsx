import { screen, waitFor, within } from '@testing-library/react'
import { setupUser } from '../../test/userEvent'
import { http, HttpResponse } from 'msw'
import { describe, expect, it } from 'vitest'
import { render } from '../../test/render'
import { buildUser } from '../../test/fixtures'
import { useAuthStore } from '../auth/authStore'
import { server } from '../../test/server'
import type { WidgetRepository } from '../../contracts/generated/dashboards'
import { WidgetRepositoriesPage } from './WidgetRepositoriesPage'

function repository(overrides: Partial<WidgetRepository>): WidgetRepository {
  return {
    id: '11111111-1111-4111-8111-111111111111',
    name: 'Owned widgets',
    url: 'registry.example.org/acme/widgets',
    branch: 'main',
    path: '/',
    lastSyncStatus: 'Success',
    enabled: true,
    trustLevel: 'Community',
    createdByUserId: '22222222-2222-4222-8222-222222222222',
    createdUtc: '2026-05-01T00:00:00Z',
    provider: 'Oci',
    ...overrides,
  }
}

describe('WidgetRepositoriesPage', () => {
  it('marks a repository owned by an index and keeps it from being disabled or deleted', async () => {
    server.use(
      http.get('/api/widgets/repositories', () =>
        HttpResponse.json([
          repository({ ownerIndexId: '33333333-3333-4333-8333-333333333333' }),
          repository({ id: '44444444-4444-4444-8444-444444444444', name: 'Standalone widgets' }),
        ]),
      ),
    )
    render(<WidgetRepositoriesPage />)

    const owned = (await screen.findByText('Owned widgets')).closest('tr')!
    expect(within(owned).getByText(/managed by index/i)).toBeInTheDocument()
    expect(within(owned).getByRole('switch')).toBeDisabled()
    expect(within(owned).getByRole('button', { name: /^delete /i })).toBeDisabled()

    const standalone = screen.getByText('Standalone widgets').closest('tr')!
    expect(within(standalone).queryByText(/managed by index/i)).not.toBeInTheDocument()
    expect(within(standalone).getByRole('switch')).toBeEnabled()
    expect(within(standalone).getByRole('button', { name: /^delete /i })).toBeEnabled()
  })

  it('keeps the data and disables the write controls with the notice while custom repositories is off', async () => {
    server.use(
      http.get('/api/widgets/repositories', () =>
        HttpResponse.json([
          repository({ ownerIndexId: '33333333-3333-4333-8333-333333333333' }),
          repository({ id: '44444444-4444-4444-8444-444444444444', name: 'Standalone widgets' }),
        ]),
      ),
    )
    useAuthStore.setState({
      status: 'authenticated',
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], customRepositories: false }),
    })

    try {
      render(<WidgetRepositoriesPage />)

      const standalone = (await screen.findByText('Standalone widgets')).closest('tr')!
      expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
      expect(screen.getByRole('button', { name: /add repository/i })).toBeDisabled()
      expect(within(standalone).getByRole('switch')).toBeDisabled()
      expect(within(standalone).getByRole('button', { name: /^delete /i })).toBeDisabled()
      expect(within(standalone).getByRole('button', { name: /^sync now /i })).toBeDisabled()
      const owned = screen.getByText('Owned widgets').closest('tr')!
      expect(within(owned).getByRole('button', { name: /^sync now /i })).toBeEnabled()
    } finally {
      useAuthStore.setState({ status: 'unknown', user: null })
    }
  })

  it('shows why a repository could not be deleted', async () => {
    const reason = "Widget repository 'Standalone widgets' has installed widgets: clock."
    server.use(
      http.get('/api/widgets/repositories', () => HttpResponse.json([repository({ name: 'Standalone widgets' })])),
      http.delete('/api/widgets/repositories/:id', () =>
        HttpResponse.json({ title: 'Conflict', status: 409, detail: reason }, { status: 409 }),
      ),
    )
    const user = setupUser()
    render(<WidgetRepositoriesPage />)

    await user.click(await screen.findByRole('button', { name: /^delete standalone/i }))
    const dialog = await screen.findByRole('dialog')
    await user.click(within(dialog).getByRole('button', { name: /^delete$/i }))

    expect(await within(dialog).findByText(reason)).toBeInTheDocument()
  })

  it('shows that a sync which finds nothing new did run', async () => {
    let stored = repository({ name: 'Quiet widgets', lastFetchedUtc: undefined })
    server.use(
      http.get('/api/widgets/repositories', () => HttpResponse.json([stored])),
      http.post('/api/widgets/repositories/:id/sync', () => {
        stored = { ...stored, lastFetchedUtc: '2026-05-02T00:00:00Z' }
        return new HttpResponse(null, { status: 204 })
      }),
    )
    const user = setupUser()
    useAuthStore.setState({ status: 'authenticated', user: buildUser(['integrations.manage'], ['Administrator']) })

    try {
      render(<WidgetRepositoriesPage />)
      expect(await screen.findByText('Never fetched')).toBeInTheDocument()

      await user.click(screen.getByRole('button', { name: /^sync now /i }))

      await waitFor(() => expect(screen.queryByText('Never fetched')).not.toBeInTheDocument())
    } finally {
      useAuthStore.setState({ status: 'unknown', user: null })
    }
  })
})
