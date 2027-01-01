import { screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import type { WidgetGalleryDetail, WidgetGalleryInstalled } from '../../contracts/generated/dashboards'
import { apiClient } from '../../lib/api'
import { ApiError } from '../../lib/apiErrors'
import { queryClient } from '../../lib/queryClient'
import { render, renderApp, warmUpRoute } from '../../test/render'
import { setupUser } from '../../test/userEvent'
import { admittedInWarnMode, TOO_OLD_MESSAGE, tooOld } from '../../test/widgetSdk'
import { WidgetCard } from './gallery/WidgetCard'
import { WidgetInstallDialog } from './gallery/WidgetInstallDialog'
import { WidgetDetailDialog } from './WidgetDetailDialog'

const detail: WidgetGalleryDetail = {
  widgetId: 'energy-flow',
  repositoryId: 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee',
  repositoryName: 'Test Repo',
  trustLevel: 'Verified',
  name: 'Energy Flow',
  version: '2.0.0',
  tags: [],
  author: null,
  description: null,
  isTampered: false,
  installedVersion: null,
  updateAvailable: false,
  manifestJson: '{"id":"energy-flow","version":"2.0.0","displayName":"Energy Flow","minSdkVersion":"2.5.0"}',
  category: null,
  screenshotUrl: null,
  installCount: 0,
  fetchedUtc: new Date().toISOString(),
  origin: 'standalone',
  minBackendVersion: null,
  changelogUrl: null,
  sourceUrl: null,
  yanked: false,
  installedYanked: false,
  sdkCompatibility: tooOld,
} as WidgetGalleryDetail

const installation: WidgetGalleryInstalled = {
  installationId: 'inst-1',
  repositoryId: detail.repositoryId,
  repositoryName: 'Test Repo',
  widgetId: 'energy-flow',
  installedVersion: '1.0.0',
  installedUtc: new Date().toISOString(),
  dashboardReferenceCount: 0,
  installedYanked: false,
  sdkCompatibility: null,
}

beforeAll(async () => {
  vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([installation])
  await warmUpRoute({ path: '/app/widgets/installed' }, (wait) => screen.findByText('energy-flow', {}, wait))
  vi.restoreAllMocks()
})

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

describe('a widget that needs an SDK this Reeve does not provide', () => {
  it('is marked on its gallery card, and an admitted one is not', () => {
    const view = render(<WidgetCard item={{ ...detail }} onDetails={() => {}} />)

    expect(screen.getByText('Needs a newer Reeve backend')).toBeInTheDocument()
    view.unmount()

    render(<WidgetCard item={{ ...detail, sdkCompatibility: admittedInWarnMode }} onDetails={() => {}} />)

    expect(screen.queryByText('Needs a newer Reeve backend')).not.toBeInTheDocument()
  })

  it('cannot be installed from the install dialog, which says why', () => {
    render(<WidgetInstallDialog widget={detail} onClose={vi.fn()} onInstalled={vi.fn()} />)

    expect(screen.getByRole('button', { name: 'Install' })).toBeDisabled()
    expect(screen.getByText(TOO_OLD_MESSAGE)).toBeInTheDocument()
    expect(screen.getByText('Minimum Reeve SDK: 2.5.0')).toBeInTheDocument()
    expect(screen.queryByText('No minimum backend version declared')).not.toBeInTheDocument()
  })

  it('shows the server text when the install is refused with 409', async () => {
    vi.spyOn(apiClient.widgets, 'installGalleryWidget').mockRejectedValue(
      new ApiError(TOO_OLD_MESSAGE, 409, 'sdk_too_old'),
    )
    const user = setupUser()
    render(
      <WidgetInstallDialog widget={{ ...detail, sdkCompatibility: null }} onClose={vi.fn()} onInstalled={vi.fn()} />,
    )

    await user.click(screen.getByRole('button', { name: 'Install' }))

    expect(await screen.findByText(TOO_OLD_MESSAGE)).toBeInTheDocument()
  })

  it('can neither be installed nor previewed on its details page', async () => {
    vi.spyOn(apiClient.widgets, 'getGalleryDetail').mockResolvedValue(detail)
    const preview = vi.spyOn(apiClient.widgets, 'createPreviewSession')

    await renderApp({ path: `/app/widgets/gallery/${detail.repositoryId}/energy-flow` })

    expect(await screen.findByText(TOO_OLD_MESSAGE)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Install' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Preview' })).toBeDisabled()
    expect(screen.getByText('2.5.0 (this Reeve provides SDK 2.0.0)')).toBeInTheDocument()
    expect(preview).not.toHaveBeenCalled()
  })

  it('cannot be installed from the catalogue dialog, which says why', async () => {
    vi.spyOn(apiClient.widgets, 'getWidgetDetails').mockResolvedValue(detail)
    render(<WidgetDetailDialog repoId={detail.repositoryId} widgetId="energy-flow" onClose={vi.fn()} />)

    expect(await screen.findByText(TOO_OLD_MESSAGE)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Install' })).toBeDisabled()
  })

  it('is marked in the catalogue', async () => {
    vi.spyOn(apiClient.widgets, 'listWidgets').mockResolvedValue([detail])

    await renderApp({ path: '/app/widgets' })

    expect(await screen.findByText('Needs a newer Reeve backend')).toBeInTheDocument()
  })

  it('is marked on the installed page when the installed release no longer fits', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([{ ...installation, sdkCompatibility: tooOld }])

    await renderApp({ path: '/app/widgets/installed' })

    expect(await screen.findByText(TOO_OLD_MESSAGE)).toBeInTheDocument()
    expect(screen.getByText('Needs a newer Reeve backend')).toBeInTheDocument()
  })

  it('is not offered as an update, and the installed page says why', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([installation])
    vi.spyOn(apiClient.widgets, 'checkForUpdates').mockResolvedValue({
      hasUpdate: false,
      installedVersion: '1.0.0',
      latestVersion: '2.0.0',
      latestYanked: false,
      sdkCompatibility: tooOld,
    })
    const user = setupUser()
    await renderApp({ path: '/app/widgets/installed' })

    await user.click(await screen.findByRole('button', { name: /check for updates/i }))

    expect(await screen.findByText(TOO_OLD_MESSAGE)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Update' })).toBeDisabled()
    expect(screen.queryByText('Up to date')).not.toBeInTheDocument()
  })

  it('shows the server text when an update is refused with 409', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalled').mockResolvedValue([installation])
    vi.spyOn(apiClient.widgets, 'checkForUpdates').mockResolvedValue({
      hasUpdate: true,
      installedVersion: '1.0.0',
      latestVersion: '2.0.0',
      latestYanked: false,
      sdkCompatibility: null,
    })
    const update = vi
      .spyOn(apiClient.widgets, 'updateInstalled')
      .mockRejectedValue(new ApiError(TOO_OLD_MESSAGE, 409, 'sdk_too_old'))
    const user = setupUser()
    await renderApp({ path: '/app/widgets/installed' })
    await user.click(await screen.findByRole('button', { name: /check for updates/i }))

    await user.click(await screen.findByRole('button', { name: 'Update' }))

    await waitFor(() => expect(update).toHaveBeenCalled())
    expect(within(document.body).getByText(TOO_OLD_MESSAGE)).toBeInTheDocument()
  })
})
