import { describe, it, expect, vi, beforeEach } from 'vitest'
import { screen } from '@testing-library/react'
import { setupUser } from '../../../test/userEvent'
import { render } from '../../../test/render'
import { queryClient } from '../../../lib/queryClient'
import { apiClient } from '../../../lib/api'
import { ApiError } from '../../../lib/apiErrors'
import { WidgetPicker } from './WidgetPicker'
import { useDashboardStore } from '../store/dashboardStore'
import { flushPending } from '../../../test/settle'
import { tooOld } from '../../../test/widgetSdk'
import type { CustomWidget } from '../types'

const installation = {
  installationId: '11111111-1111-1111-1111-111111111111',
  repositoryId: '22222222-2222-2222-2222-222222222222',
  widgetId: 'light-group',
  displayName: 'Room Light Group',
  installedVersion: '1.0.0',
}

const ROOT_CONTAINER_ID = 'c1'

beforeEach(() => {
  queryClient.clear()
  vi.restoreAllMocks()
  useDashboardStore.getState().enterEditMode('dash-1', {
    version: 1,
    rootContainer: { id: ROOT_CONTAINER_ID, layout: 'leaf', sizes: [], children: [], widgets: [] },
  })
  vi.spyOn(apiClient.widgets, 'getInstalledChoices').mockResolvedValue([installation])
  vi.spyOn(apiClient.widgets, 'getInstalled').mockRejectedValue(new ApiError('Forbidden', 403))
  vi.spyOn(apiClient.widgets, 'listGallery').mockRejectedValue(new ApiError('Forbidden', 403))
})

describe('WidgetPicker — installed widgets', () => {
  it('lists installed widgets for an editor who may not install widgets and adds one bound to its installation', async () => {
    const user = setupUser()
    render(<WidgetPicker open onClose={() => {}} containerId={ROOT_CONTAINER_ID} />)

    await user.click(await screen.findByText('Room Light Group'))

    const added = useDashboardStore.getState().draftDefinition?.rootContainer.widgets ?? []
    expect(added).toHaveLength(1)
    expect(added[0] as CustomWidget).toMatchObject({
      type: 'custom',
      label: 'Room Light Group',
      installationId: installation.installationId,
      repositoryId: installation.repositoryId,
      catalogWidgetId: 'light-group',
    })
  })

  it('asks for the installed widgets only once it is open', async () => {
    const choices = vi.spyOn(apiClient.widgets, 'getInstalledChoices').mockResolvedValue([installation])
    const view = render(<WidgetPicker open={false} onClose={() => {}} containerId={ROOT_CONTAINER_ID} />)
    await flushPending()

    expect(choices).not.toHaveBeenCalled()
    view.unmount()
    render(<WidgetPicker open onClose={() => {}} containerId={ROOT_CONTAINER_ID} />)
    expect(await screen.findByText('Room Light Group')).toBeInTheDocument()
    expect(choices).toHaveBeenCalledOnce()
  })

  it('says why a widget does not fit', async () => {
    vi.spyOn(apiClient.widgets, 'getInstalledChoices').mockResolvedValue([{ ...installation, sdkCompatibility: tooOld }])
    render(<WidgetPicker open onClose={() => {}} containerId={ROOT_CONTAINER_ID} />)

    expect(await screen.findByText('Needs a newer Reeve backend')).toBeInTheDocument()
  })
})
