import { screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../lib/api'
import { queryClient } from '../../lib/queryClient'
import type { WidgetGalleryDetail } from '../../contracts/generated/dashboards'
import { render } from '../../test/render'
import { setupUser } from '../../test/userEvent'
import { InstalledWidgetsPage } from './gallery/InstalledWidgetsPage'
import { WidgetInstallDialog } from './gallery/WidgetInstallDialog'
import { WidgetDetailDialog } from './WidgetDetailDialog'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

const yankedWidget: WidgetGalleryDetail = {
  widgetId: 'energy-flow',
  repositoryId: 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee',
  repositoryName: 'Test Repo',
  trustLevel: 'Verified',
  name: 'Energy Flow',
  version: '1.2.3',
  tags: [],
  author: 'Test Author',
  description: 'Energy flow widget',
  isTampered: false,
  installedVersion: undefined,
  updateAvailable: false,
  manifestJson: '{}',
  category: 'Energy',
  screenshotUrl: undefined,
  installCount: 0,
  fetchedUtc: new Date().toISOString(),
  minBackendVersion: undefined,
  changelogUrl: undefined,
  sourceUrl: undefined,
  yanked: true,
  installedYanked: false,
}

describe('a yanked widget version', () => {
  it('is installed only after the user confirms', async () => {
    const install = vi.spyOn(apiClient.widgets, 'installGalleryWidget').mockResolvedValue({
      id: 'installation-id',
      repositoryId: yankedWidget.repositoryId,
      widgetId: yankedWidget.widgetId,
      installedVersion: '1.2.3',
      installedUtc: new Date().toISOString(),
      installedByUserId: 'user-id',
    })
    const user = setupUser()
    render(<WidgetInstallDialog widget={yankedWidget} onClose={vi.fn()} onInstalled={vi.fn()} />)

    await user.click(screen.getByRole('button', { name: /^install$/i }))

    expect(await screen.findByText(/version \(1\.2\.3\) has been yanked/i)).toBeInTheDocument()
    expect(install).not.toHaveBeenCalled()

    await user.click(screen.getByRole('button', { name: /install anyway/i }))

    await waitFor(() => expect(install).toHaveBeenCalledOnce())
  })

  it('is installed from the catalog only after the user confirms', async () => {
    vi.spyOn(apiClient.widgets, 'getWidgetDetails').mockResolvedValue({ ...yankedWidget, manifestJson: '{}' })
    const install = vi.spyOn(apiClient.widgets, 'installWidget').mockReturnValue(new Promise(() => {}))
    const user = setupUser()
    render(<WidgetDetailDialog repoId={yankedWidget.repositoryId} widgetId={yankedWidget.widgetId} onClose={vi.fn()} />)

    await user.click(await screen.findByRole('button', { name: /^install$/i }))

    expect(await screen.findByText(/version \(1\.2\.3\) has been yanked/i)).toBeInTheDocument()
    expect(install).not.toHaveBeenCalled()
  })

  it('is not called an update on the installed page, and updating to it by hand asks first', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([
      {
        installationId: 'installation-id',
        repositoryId: yankedWidget.repositoryId,
        repositoryName: 'Test Repo',
        widgetId: yankedWidget.widgetId,
        installedVersion: '1.0.0',
        installedUtc: new Date().toISOString(),
        dashboardReferenceCount: 0,
        installedYanked: false,
      },
    ])
    vi.spyOn(apiClient.widgets, 'listGallery').mockResolvedValue({ items: [], totalCount: 0, page: 1, pageSize: 200 })
    vi.spyOn(apiClient.widgets, 'checkForUpdates').mockResolvedValue({
      hasUpdate: false,
      installedVersion: '1.0.0',
      latestVersion: '1.2.3',
      latestYanked: true,
    })
    const update = vi.spyOn(apiClient.widgets, 'updateInstalled').mockReturnValue(new Promise(() => {}))
    const user = setupUser()
    render(<InstalledWidgetsPage />)

    await user.click(await screen.findByTitle('Check for updates'))

    expect(await screen.findByText('Version 1.2.3 is yanked')).toBeInTheDocument()
    expect(screen.queryByText(/update to 1\.2\.3/i)).not.toBeInTheDocument()

    await user.click(screen.getByRole('button', { name: /^update$/i }))
    expect(update).not.toHaveBeenCalled()

    await user.click(await screen.findByRole('button', { name: /install anyway/i }))

    await waitFor(() => expect(update).toHaveBeenCalledOnce())
  })
})
