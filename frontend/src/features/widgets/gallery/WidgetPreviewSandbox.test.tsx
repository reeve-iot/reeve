import { cleanup, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { apiClient } from '../../../lib/api'
import { queryClient } from '../../../lib/queryClient'
import { render } from '../../../test/render'
import { WidgetPreviewSandbox } from './WidgetPreviewSandbox'

afterEach(() => {
  vi.restoreAllMocks()
  queryClient.clear()
  cleanup()
})

const SESSION_ID = 'aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee'

describe('WidgetPreviewSandbox', () => {
  it('shows loading indicator while session is being created', async () => {
    vi.spyOn(apiClient.widgets, 'endPreviewSession').mockResolvedValue(undefined)
    vi.spyOn(apiClient.widgets, 'createPreviewSession').mockImplementation(
      () => new Promise(() => { }),
    )

    render(
      <WidgetPreviewSandbox
        repoId="repo-1"
        widgetId="energy-flow"
        widgetName="Energy Flow"
      />,
    )

    expect(await screen.findByRole('progressbar')).toBeInTheDocument()
  })

  it('renders iframe with correct sandbox attribute after session is created', async () => {
    vi.spyOn(apiClient.widgets, 'createPreviewSession').mockResolvedValue({
      sessionId: SESSION_ID,
      userId: 'user-id',
      repositoryId: 'repo-1',
      widgetId: 'energy-flow',
      createdUtc: new Date().toISOString(),
      expiresUtc: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
    })

    render(
      <WidgetPreviewSandbox
        repoId="repo-1"
        widgetId="energy-flow"
        widgetName="Energy Flow"
      />,
    )

    const iframe = await screen.findByTestId('widget-preview-iframe')
    expect(iframe).toBeInTheDocument()

    expect(iframe).toHaveAttribute('sandbox', 'allow-scripts')
  })

  it('renders preview badge overlay (visual only, not an iframe attribute)', async () => {
    vi.spyOn(apiClient.widgets, 'createPreviewSession').mockResolvedValue({
      sessionId: SESSION_ID,
      userId: 'user-id',
      repositoryId: 'repo-1',
      widgetId: 'energy-flow',
      createdUtc: new Date().toISOString(),
      expiresUtc: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
    })

    render(
      <WidgetPreviewSandbox
        repoId="repo-1"
        widgetId="energy-flow"
        widgetName="Energy Flow"
      />,
    )

    await screen.findByTestId('widget-preview-iframe')
    expect(screen.getByText('Preview')).toBeInTheDocument()
  })

  it('sets data-preview-mode attribute on iframe', async () => {
    vi.spyOn(apiClient.widgets, 'createPreviewSession').mockResolvedValue({
      sessionId: SESSION_ID,
      userId: 'user-id',
      repositoryId: 'repo-1',
      widgetId: 'energy-flow',
      createdUtc: new Date().toISOString(),
      expiresUtc: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
    })

    render(
      <WidgetPreviewSandbox
        repoId="repo-1"
        widgetId="energy-flow"
        widgetName="Energy Flow"
      />,
    )

    const iframe = await screen.findByTestId('widget-preview-iframe')
    expect(iframe).toHaveAttribute('data-preview-mode', 'true')
  })

  it('calls endPreviewSession on unmount', async () => {
    const endSpy = vi.spyOn(apiClient.widgets, 'endPreviewSession').mockResolvedValue(undefined)
    vi.spyOn(apiClient.widgets, 'createPreviewSession').mockResolvedValue({
      sessionId: SESSION_ID,
      userId: 'user-id',
      repositoryId: 'repo-1',
      widgetId: 'energy-flow',
      createdUtc: new Date().toISOString(),
      expiresUtc: new Date(Date.now() + 15 * 60 * 1000).toISOString(),
    })

    render(
      <WidgetPreviewSandbox
        repoId="repo-1"
        widgetId="energy-flow"
        widgetName="Energy Flow"
      />,
    )

    await screen.findByTestId('widget-preview-iframe')

    cleanup()

    await waitFor(() => {
      expect(endSpy).toHaveBeenCalledWith(SESSION_ID)
    })
  })

  it('shows error message when session creation fails', async () => {
    vi.spyOn(apiClient.widgets, 'createPreviewSession').mockRejectedValue(
      new Error('Preview session failed'),
    )

    render(
      <WidgetPreviewSandbox
        repoId="repo-1"
        widgetId="energy-flow"
        widgetName="Energy Flow"
      />,
    )

    await screen.findByText(/failed to start preview session/i)
  })
})
