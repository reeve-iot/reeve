import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import type { WidgetGalleryInstalled } from '../../../contracts/generated/dashboards'
import { renderApp, warmUpRoute } from '../../../test/render'
import { changesFrom } from '../../../test/changes'

beforeAll(async () => {
  vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([
    makeInstalled({ widgetId: 'energy-flow', installedVersion: '1.0.0' }),
    makeInstalled({ installationId: 'inst-2', widgetId: 'presence-map', installedVersion: '2.1.0' }),
  ])
  await warmUpRoute({ path: '/app/widgets/installed' }, (wait) => screen.findByText('energy-flow', {}, wait))
  vi.restoreAllMocks()
})

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

function makeInstalled(overrides: Partial<WidgetGalleryInstalled> = {}): WidgetGalleryInstalled {
  return {
    installationId: 'inst-1',
    repositoryId: 'repo-1',
    repositoryName: 'Test Repo',
    widgetId: 'energy-flow',
    installedVersion: '1.0.0',
    installedUtc: new Date().toISOString(),
    dashboardReferenceCount: 0,
    ...overrides,
  }
}

describe('InstalledWidgetsPage', () => {
  it('renders installed widget rows', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([
      makeInstalled({ widgetId: 'energy-flow', installedVersion: '1.0.0' }),
      makeInstalled({ installationId: 'inst-2', widgetId: 'presence-map', installedVersion: '2.1.0' }),
    ])

    await renderApp({ path: '/app/widgets/installed' })

    expect(await screen.findByText('energy-flow')).toBeInTheDocument()
    expect(await screen.findByText('presence-map')).toBeInTheDocument()
  })

  it('shows the catalogue display name for an installed widget', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([
      makeInstalled({ installationId: 'inst-1', widgetId: 'light-group', repositoryId: 'repo-1' }),
    ])
    vi.spyOn(apiClient.widgets, 'listGallery').mockResolvedValue({
      items: [{ widgetId: 'light-group', repositoryId: 'repo-1', name: 'Room Light Group', version: '1.0.0' }],
      totalCount: 1,
      page: 1,
      pageSize: 200,
    } as never)

    await renderApp({ path: '/app/widgets/installed' })

    expect(await screen.findByText('Room Light Group')).toBeInTheDocument()
  })

  it('renders empty state when no widgets are installed', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([])

    await renderApp({ path: '/app/widgets/installed' })

    expect(await screen.findByText(/no widgets installed/i)).toBeInTheDocument()
  })

  it('calls checkForUpdates when check button is clicked', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([
      makeInstalled({ installationId: 'inst-1', widgetId: 'energy-flow' }),
    ])
    const checkSpy = vi.spyOn(apiClient.widgets, 'checkForUpdates').mockResolvedValue({
      hasUpdate: false,
      installedVersion: '1.0.0',
      latestVersion: '1.0.0',
    })

    const user = setupUser()
    await renderApp({ path: '/app/widgets/installed' })

    const checkBtn = await screen.findByRole('button', { name: /check for updates/i })
    await user.click(checkBtn)

    await waitFor(() => {
      expect(checkSpy).toHaveBeenCalledWith('inst-1')
    })
  })

  it('shows update available chip when update is found', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([
      makeInstalled({ installationId: 'inst-1', widgetId: 'energy-flow', installedVersion: '1.0.0' }),
    ])
    vi.spyOn(apiClient.widgets, 'checkForUpdates').mockResolvedValue({
      hasUpdate: true,
      installedVersion: '1.0.0',
      latestVersion: '2.0.0',
    })

    const user = setupUser()
    await renderApp({ path: '/app/widgets/installed' })

    const checkBtn = await screen.findByRole('button', { name: /check for updates/i })
    await user.click(checkBtn)

    expect(await screen.findByText(/update to 2\.0\.0/i)).toBeInTheDocument()
  })

  it('updates an installation in place from the update chip and refreshes the list', async () => {
    const getInstalled = vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([
      makeInstalled({ installationId: 'inst-1', widgetId: 'energy-flow', installedVersion: '1.0.0' }),
    ])
    vi.spyOn(apiClient.widgets, 'checkForUpdates').mockResolvedValue({
      hasUpdate: true,
      installedVersion: '1.0.0',
      latestVersion: '2.0.0',
    })
    const updateSpy = vi.spyOn(apiClient.widgets, 'updateInstalled').mockResolvedValue({
      id: 'inst-1',
      repositoryId: 'repo-1',
      widgetId: 'energy-flow',
      installedVersion: '2.0.0',
    } as never)

    const user = setupUser()
    await renderApp({ path: '/app/widgets/installed' })
    await user.click(await screen.findByRole('button', { name: /check for updates/i }))
    const callsBefore = getInstalled.mock.calls.length
    await user.click(await screen.findByRole('button', { name: 'Update' }))

    await waitFor(() => expect(updateSpy).toHaveBeenCalledWith('inst-1'))
    await changesFrom()('Widget')
    await waitFor(() => expect(getInstalled.mock.calls.length).toBeGreaterThan(callsBefore))
    expect(screen.queryByRole('button', { name: 'Update' })).not.toBeInTheDocument()
  })

  it('says why an update was refused', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([
      makeInstalled({ installationId: 'inst-1', widgetId: 'energy-flow', installedVersion: '1.0.0' }),
    ])
    vi.spyOn(apiClient.widgets, 'checkForUpdates').mockResolvedValue({
      hasUpdate: true,
      installedVersion: '1.0.0',
      latestVersion: '2.0.0',
    })
    vi.spyOn(apiClient.widgets, 'updateInstalled').mockRejectedValue(
      new Error("The repository no longer lists widget 'energy-flow', so there is nothing to update it to."),
    )

    const user = setupUser()
    await renderApp({ path: '/app/widgets/installed' })
    await user.click(await screen.findByRole('button', { name: /check for updates/i }))
    await user.click(await screen.findByRole('button', { name: 'Update' }))

    expect(await screen.findByText(/no longer lists widget 'energy-flow'/)).toBeInTheDocument()
  })

  it('opens uninstall dialog when delete button is clicked', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([
      makeInstalled({ installationId: 'inst-1', widgetId: 'energy-flow' }),
    ])

    const user = setupUser()
    await renderApp({ path: '/app/widgets/installed' })

    const deleteBtn = await screen.findByRole('button', { name: /uninstall/i })
    await user.click(deleteBtn)

    expect(await screen.findByRole('dialog')).toBeInTheDocument()
  })
})
