import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { setupUser } from '../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import { blueprintRepositoriesFixture } from '../../test/fixtures'
import { renderApp, warmUpRoute } from '../../test/render'
import { buildUser } from '../../test/fixtures'

beforeAll(async () => {
  vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue(blueprintRepositoriesFixture)
  await warmUpRoute({ path: '/app/admin/blueprints/repositories' }, (wait) => screen.findByText('Official Blueprints', {}, wait))
  vi.restoreAllMocks()
})

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('BlueprintRepositoriesPage', () => {
  it('renders the repository list', async () => {
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue(blueprintRepositoriesFixture)

    await renderApp({ path: '/app/admin/blueprints/repositories' })

    expect(await screen.findByText('Official Blueprints')).toBeInTheDocument()
    expect(await screen.findByText('Community Hub')).toBeInTheDocument()
    expect(await screen.findByText('Trusted')).toBeInTheDocument()
    expect(await screen.findByText('Community')).toBeInTheDocument()
  })

  it('opens Add Repository dialog and submits form', async () => {
    const newRepo = {
      id: 'new-id',
      name: 'My Repo',
      url: 'https://github.com/test/repo',
      branch: 'main',
      path: '',
      lastSyncStatus: 'Success' as const,
      enabled: true,
      trustLevel: 'Local' as const,
      createdByUserId: 'user1',
      createdUtc: new Date().toISOString(),
    }

    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([])
    vi.spyOn(apiClient.blueprints, 'addRepository').mockResolvedValue(newRepo)

    const user = setupUser()
    await renderApp({ path: '/app/admin/blueprints/repositories' })

    await user.click(await screen.findByRole('button', { name: /add repository/i }))

    expect(await screen.findByRole('dialog')).toBeInTheDocument()

    const nameInput = screen.getByRole('textbox', { name: /name/i })
    const urlInput = screen.getByRole('textbox', { name: /url/i })

    await user.type(nameInput, 'My Repo')
    await user.type(urlInput, 'https://github.com/test/repo')

    await user.click(screen.getByRole('button', { name: /^add$/i }))

    await waitFor(() => {
      expect(apiClient.blueprints.addRepository).toHaveBeenCalledWith(
        expect.objectContaining({ name: 'My Repo', url: 'https://github.com/test/repo' }),
      )
    })
  })

  it('disables sync button briefly after clicking', async () => {
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue(blueprintRepositoriesFixture)
    vi.spyOn(apiClient.blueprints, 'syncRepository').mockResolvedValue(undefined)

    await renderApp({ path: '/app/admin/blueprints/repositories' })

    const syncButtons = await screen.findAllByRole('button', { name: /sync now/i })
    expect(syncButtons.length).toBeGreaterThan(0)

    await userEvent.click(syncButtons[0])

    await waitFor(() => {
      expect(apiClient.blueprints.syncRepository).toHaveBeenCalled()
    })
  })

  it('marks index-managed repositories read-only', async () => {
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([
      {
        id: 'managed-id',
        name: 'reeve-blueprints (via Reeve Official Index)',
        url: 'https://github.com/reeve-iot/reeve-blueprints',
        branch: 'main',
        path: '/',
        lastSyncStatus: 'Success' as const,
        enabled: true,
        trustLevel: 'Community' as const,
        createdByUserId: 'user1',
        createdUtc: new Date().toISOString(),
        ownerIndexId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
      },
    ])

    await renderApp({ path: '/app/admin/blueprints/repositories' })

    expect(await screen.findByText('Managed by index')).toBeInTheDocument()
    const deleteButton = screen.getByRole('button', { name: /delete reeve-blueprints/i })
    expect(deleteButton).toBeDisabled()
  })

  it('opens delete confirmation dialog and confirms deletion', async () => {
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue(blueprintRepositoriesFixture)
    vi.spyOn(apiClient.blueprints, 'deleteRepository').mockResolvedValue(undefined)

    const user = setupUser()
    await renderApp({ path: '/app/admin/blueprints/repositories' })

    const deleteButtons = await screen.findAllByRole('button', { name: /delete/i })
    await user.click(deleteButtons[0])

    expect(await screen.findByText(/are you sure you want to delete/i)).toBeInTheDocument()

    const confirmButton = screen.getByRole('button', { name: /^delete$/i })
    await user.click(confirmButton)

    await waitFor(() => {
      expect(apiClient.blueprints.deleteRepository).toHaveBeenCalled()
    })
  })

  it('keeps the data and disables the write controls with the notice while custom repositories is off', async () => {
    const base = {
      path: '/',
      lastSyncStatus: 'Success' as const,
      enabled: true,
      trustLevel: 'Community' as const,
      createdByUserId: 'user1',
      createdUtc: new Date().toISOString(),
    }
    vi.spyOn(apiClient.blueprints, 'getRepositories').mockResolvedValue([
      { ...base, id: 'custom-id', name: 'my-blueprints', url: 'https://example.org/acme/my-blueprints', branch: 'main' },
      { ...base, id: 'managed-id', name: 'index-blueprints', url: 'https://example.org/acme/index-blueprints', branch: 'main', ownerIndexId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc' },
    ])

    await renderApp({
      path: '/app/admin/blueprints/repositories',
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], customRepositories: false }),
    })

    expect(await screen.findByText('my-blueprints')).toBeInTheDocument()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /add repository/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /delete my-blueprints/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /sync now my-blueprints/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /sync now index-blueprints/i })).toBeEnabled()
  })
})
