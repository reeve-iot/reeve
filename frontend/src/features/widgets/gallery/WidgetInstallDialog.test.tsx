import { screen, waitFor } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import type { WidgetGalleryDetail } from '../../../contracts/generated/dashboards'
import { render } from '../../../test/render'
import { WidgetInstallDialog } from './WidgetInstallDialog'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
})

const baseWidget: WidgetGalleryDetail = {
  widgetId: 'energy-flow',
  repositoryId: 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee',
  repositoryName: 'Test Repo',
  trustLevel: 'Community',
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
  installCount: 10,
  fetchedUtc: new Date().toISOString(),
  minBackendVersion: undefined,
  changelogUrl: undefined,
  sourceUrl: undefined,
}

describe('WidgetInstallDialog', () => {
  it('renders widget name and version', () => {
    render(
      <WidgetInstallDialog
        widget={baseWidget}
        onClose={vi.fn()}
        onInstalled={vi.fn()}
      />,
    )

    expect(screen.getByText('Energy Flow')).toBeInTheDocument()
    expect(screen.getByText(/v1\.2\.3/)).toBeInTheDocument()
  })

  it('renders compatibility chips with repository name and trust level', () => {
    render(
      <WidgetInstallDialog
        widget={baseWidget}
        onClose={vi.fn()}
        onInstalled={vi.fn()}
      />,
    )

    expect(screen.getByText(/repository: test repo/i)).toBeInTheDocument()
    expect(screen.getByText(/trust: community/i)).toBeInTheDocument()
  })

  it('renders minBackendVersion chip when declared', () => {
    render(
      <WidgetInstallDialog
        widget={{ ...baseWidget, minBackendVersion: '2.0.0' }}
        onClose={vi.fn()}
        onInstalled={vi.fn()}
      />,
    )

    expect(screen.getByText(/requires backend v2\.0\.0\+/i)).toBeInTheDocument()
  })

  it('disables Install button and shows error when widget is tampered', () => {
    render(
      <WidgetInstallDialog
        widget={{ ...baseWidget, isTampered: true }}
        onClose={vi.fn()}
        onInstalled={vi.fn()}
      />,
    )

    const installBtn = screen.getByRole('button', { name: /^install$/i })
    expect(installBtn).toBeDisabled()
    expect(screen.getByText(/checksum verification/i)).toBeInTheDocument()
  })

  it('calls installGalleryWidget and onInstalled on success', async () => {
    const onInstalled = vi.fn()
    const installSpy = vi.spyOn(apiClient.widgets, 'installGalleryWidget').mockResolvedValue({
      id: 'installation-id',
      repositoryId: baseWidget.repositoryId,
      widgetId: baseWidget.widgetId,
      installedVersion: '1.2.3',
      pinnedToVersion: undefined,
      installedUtc: new Date().toISOString(),
      installedByUserId: 'user-id',
    })

    const user = setupUser()
    render(
      <WidgetInstallDialog
        widget={baseWidget}
        onClose={vi.fn()}
        onInstalled={onInstalled}
      />,
    )

    await user.click(screen.getByRole('button', { name: /^install$/i }))

    await waitFor(() => {
      expect(installSpy).toHaveBeenCalledWith(baseWidget.repositoryId, baseWidget.widgetId)
      expect(onInstalled).toHaveBeenCalledOnce()
    })
  })

  it('calls onClose when Cancel is clicked', async () => {
    const onClose = vi.fn()
    vi.spyOn(apiClient.widgets, 'installGalleryWidget').mockResolvedValue({
      id: 'installation-id',
      repositoryId: baseWidget.repositoryId,
      widgetId: baseWidget.widgetId,
      installedVersion: '1.2.3',
      installedUtc: new Date().toISOString(),
      installedByUserId: 'user-id',
    })

    const user = setupUser()
    render(
      <WidgetInstallDialog
        widget={baseWidget}
        onClose={onClose}
        onInstalled={vi.fn()}
      />,
    )

    await user.click(screen.getByRole('button', { name: /cancel/i }))

    expect(onClose).toHaveBeenCalledOnce()
  })
})
