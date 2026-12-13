import { screen, waitFor } from '@testing-library/react'
import userEvent from '@testing-library/user-event'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { renderApp, warmUpRoute } from '../../test/render'
import type { PluginRepository } from '../../contracts/generated/plugins'
import { buildUser } from '../../test/fixtures'

const repoFixture: PluginRepository = {
  id: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
  slug: 'acme/reeve-foo',
  displayName: 'Acme Foo',
  description: 'Demo plugin source',
  isEnabled: true,
  provider: 'GitHub',
  lastSyncedAtUtc: '2026-05-20T10:00:00Z',
  lastSyncError: null,
  createdByUserId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  createdAtUtc: '2026-05-19T00:00:00Z',
}

afterEach(() => {
  vi.restoreAllMocks()
})

beforeAll(async () => {
  vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])
  await warmUpRoute({ path: '/app/admin/plugin-repositories' }, (wait) => screen.findByText('acme/reeve-foo', {}, wait))
  vi.restoreAllMocks()
}, 300_000)

describe('PluginRepositoriesPage', () => {
  it('shows restricted message when user lacks integrations.manage permission', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([])

    await renderApp({
      path: '/app/admin/plugin-repositories',
      user: {
        id: 'user-1',
        userName: 'user',
        displayName: 'User',
        email: null,
        mustChangePassword: false,
        roles: [],
        permissions: [],
      },
    })

    expect(await screen.findByText(/plugin repository management is restricted/i)).toBeInTheDocument()
  })

  it('renders an empty state when there are no repositories', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([])

    await renderApp({ path: '/app/admin/plugin-repositories' })

    expect(await screen.findByText(/no plugin repositories yet/i)).toBeInTheDocument()
  })

  it('lists registered repositories', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture])

    await renderApp({ path: '/app/admin/plugin-repositories' })

    expect(await screen.findByText('acme/reeve-foo')).toBeInTheDocument()
    expect(screen.getByText('Acme Foo')).toBeInTheDocument()
  })

  it('submits Add repository with the right payload', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([])
    const addSpy = vi
      .spyOn(apiClient.pluginRepositories, 'add')
      .mockResolvedValue(repoFixture)

    await renderApp({ path: '/app/admin/plugin-repositories' })

    const openButton = await screen.findByRole('button', { name: /add repository/i })
    await userEvent.click(openButton)

    const slugInput = await screen.findByLabelText(/plugin repository slug/i)
    await userEvent.click(slugInput)
    await userEvent.paste('acme/reeve-foo')

    const displayInput = screen.getByLabelText(/plugin repository display name/i)
    await userEvent.click(displayInput)
    await userEvent.paste('Acme Foo')

    const submitButton = screen.getAllByRole('button', { name: /^add$/i })[0]
    await userEvent.click(submitButton)

    await waitFor(() => expect(addSpy).toHaveBeenCalledTimes(1))
    expect(addSpy).toHaveBeenCalledWith({
      slug: 'acme/reeve-foo',
      displayName: 'Acme Foo',
      description: null,
      provider: 'GitHub',
      credentialId: undefined,
    })
  })

  it('marks index-managed repositories read-only', async () => {
    const managed: PluginRepository = {
      ...repoFixture,
      slug: 'registry.example:5000/reeve/reeve-matter',
      displayName: 'Matter',
      ownerIndexId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
    }
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([managed])

    await renderApp({ path: '/app/admin/plugin-repositories' })

    expect(await screen.findByText('Managed by index')).toBeInTheDocument()
    const deleteButton = screen.getByRole('button', { name: /delete registry\.example/i })
    expect(deleteButton).toBeDisabled()
  })

  it('rejects malformed slug in the Add dialog without calling the API', async () => {
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([])
    const addSpy = vi.spyOn(apiClient.pluginRepositories, 'add')

    await renderApp({ path: '/app/admin/plugin-repositories' })

    await userEvent.click(await screen.findByRole('button', { name: /add repository/i }))
    await userEvent.type(await screen.findByLabelText(/plugin repository slug/i), 'not-a-valid-slug')

    const submitButton = screen.getAllByRole('button', { name: /^add$/i })[0]
    await userEvent.click(submitButton)

    expect(await screen.findByText(/slug must be in the form owner\/repo/i)).toBeInTheDocument()
    expect(addSpy).not.toHaveBeenCalled()
  })

  it('keeps the list and disables the write controls with the notice while custom repositories is off', async () => {
    const indexOwned: PluginRepository = {
      ...repoFixture,
      id: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc',
      slug: 'registry.example:5000/reeve/reeve-matter',
      displayName: 'Matter',
      ownerIndexId: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd',
    }
    vi.spyOn(apiClient.pluginRepositories, 'list').mockResolvedValue([repoFixture, indexOwned])

    await renderApp({
      path: '/app/admin/plugin-repositories',
      user: buildUser(['integrations.manage'], ['Administrator'], { matterBridge: true, managedFeatures: [], customRepositories: false }),
    })

    expect(await screen.findByText('acme/reeve-foo')).toBeInTheDocument()
    expect(screen.getByText('Switched off by the deployment', { selector: 'p' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /add repository/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /delete acme\/reeve-foo/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /sync acme\/reeve-foo/i })).toBeDisabled()
    expect(screen.getByRole('button', { name: /sync registry\.example/i })).toBeEnabled()
  })
})
